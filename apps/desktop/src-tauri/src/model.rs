use crate::runner;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use std::{
    env, fs,
    io::Read,
    path::{Path, PathBuf},
    time::{Duration, Instant},
};
use uuid::Uuid;

const SETTINGS_FILE: &str = "settings.json";
const MODELS_FILE: &str = "models.json";
const SETTINGS_LIMIT: u64 = 256 * 1024;
const MODELS_LIMIT: u64 = 1024 * 1024;
const CREDENTIAL_LIMIT: u64 = 64 * 1024;
const MAX_MODELS_LIST: usize = 64;
const MAX_PROVIDER_LEN: usize = 64;
const MAX_BASE_URL_LEN: usize = 2048;
const MAX_MODEL_LEN: usize = 256;
const MAX_API_KEY_LEN: usize = 4096;
const MAX_TEST_TEXT_CHARS: usize = 200;
const CREDENTIAL_BINDING: &str = "Embit.Desktop.ModelCredential.v1:";
const CREDENTIAL_PLACEHOLDER: &str = "$EMBIT_MODEL_API_KEY";
const TEST_PROMPT: &str = "连通性测试：请只回复 OK";
const TEST_TIMEOUT: Duration = Duration::from_secs(30);
const PROTOCOLS: [&str; 4] = [
    "openai-completions",
    "openai-responses",
    "anthropic-messages",
    "google-generative-ai",
];

pub fn agent_dir() -> Option<PathBuf> {
    for key in ["EMBIT_CODING_AGENT_DIR", "CHIPDECK_CODING_AGENT_DIR"] {
        if let Some(path) = env::var_os(key).filter(|path| !path.is_empty()) {
            return Some(PathBuf::from(path)).filter(|dir| dir.is_absolute());
        }
    }
    let home = PathBuf::from(env::var_os("USERPROFILE").or_else(|| env::var_os("HOME"))?);
    let current = home.join(".embit/agent");
    let legacy = home.join(".chipdeck/agent");
    Some(if !current.exists() && legacy.exists() {
        legacy
    } else {
        current
    })
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum ModelCredentialState {
    HostProtected,
    Configured,
    Missing,
    Unreadable,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ModelConfigReady {
    pub configured: bool,
    pub provider: String,
    pub model: String,
    pub base_url: String,
    pub protocol: String,
    pub credential: ModelCredentialState,
    pub models: Vec<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum ReadyState {
    Ready,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ModelConfigSnapshot {
    pub state: ReadyState,
    #[serde(flatten)]
    pub config: ModelConfigReady,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum UnavailableReason {
    AgentDir,
    InvalidSettings,
    InvalidModels,
    Io,
}

#[derive(Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "state", rename_all = "lowercase")]
pub enum ModelConfigView {
    Ready(ModelConfigReady),
    Unavailable { reason: UnavailableReason },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum SaveField {
    Provider,
    BaseUrl,
    Protocol,
    Model,
    ApiKey,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum SaveFailureReason {
    AgentDir,
    InvalidConfig,
    Credential,
    Io,
}

#[derive(Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "state", rename_all = "lowercase")]
pub enum ModelConfigSaveResult {
    Saved {
        config: ModelConfigSnapshot,
        #[serde(rename = "credentialUpdated")]
        credential_updated: bool,
    },
    Invalid {
        field: SaveField,
    },
    Failed {
        reason: SaveFailureReason,
    },
}

#[derive(Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "state", rename_all = "lowercase")]
pub enum ModelConfigTestResult {
    Ok {
        text: String,
        #[serde(rename = "elapsedMs")]
        elapsed_ms: u64,
    },
    Unconfigured,
    Unavailable,
    Failed,
    Unknown,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct SaveRequest {
    #[serde(default)]
    pub provider: String,
    #[serde(default)]
    pub base_url: String,
    #[serde(default)]
    pub protocol: String,
    #[serde(default)]
    pub model: String,
    #[serde(default)]
    pub api_key: Option<String>,
}

struct Validated {
    provider: String,
    base_url: String,
    protocol: &'static str,
    model: String,
    api_key: Option<String>,
}

enum ReadError {
    Invalid,
    Io,
}

enum Limited {
    Missing,
    TooLarge,
    Io,
    Ok(Vec<u8>),
}

fn save_failed(reason: SaveFailureReason) -> ModelConfigSaveResult {
    ModelConfigSaveResult::Failed { reason }
}

fn valid_provider(provider: &str) -> bool {
    let bytes = provider.as_bytes();
    if bytes.is_empty() || bytes.len() > MAX_PROVIDER_LEN {
        return false;
    }
    if !bytes[0].is_ascii_alphanumeric() {
        return false;
    }
    bytes
        .iter()
        .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

fn valid_model(model: &str) -> bool {
    if model.is_empty() || model.len() > MAX_MODEL_LEN || model.starts_with('-') {
        return false;
    }
    !model.chars().any(|c| c.is_control() || c.is_whitespace())
}

fn valid_base_url(base_url: &str) -> bool {
    if base_url.is_empty() || base_url.len() > MAX_BASE_URL_LEN {
        return false;
    }
    if base_url
        .chars()
        .any(|c| c.is_control() || c.is_whitespace() || c == '#')
    {
        return false;
    }
    let rest = if let Some(rest) = base_url.strip_prefix("https://") {
        rest
    } else if let Some(rest) = base_url.strip_prefix("http://") {
        rest
    } else {
        return false;
    };
    if rest.is_empty() {
        return false;
    }
    let authority = rest.split(['/', '?']).next().unwrap_or("");
    if authority.is_empty() || authority.contains('@') {
        return false;
    }
    if let Some(after_bracket) = authority.strip_prefix('[') {
        match after_bracket.find(']') {
            Some(close) => close > 0,
            None => false,
        }
    } else {
        let host = authority.split(':').next().unwrap_or("");
        !host.is_empty()
    }
}

fn valid_protocol(protocol: &str) -> Option<&'static str> {
    PROTOCOLS.iter().copied().find(|known| *known == protocol)
}

fn validate_request(request: &SaveRequest) -> Result<Validated, SaveField> {
    let provider = request.provider.trim();
    if !valid_provider(provider) {
        return Err(SaveField::Provider);
    }
    let base_url = request.base_url.trim();
    if !valid_base_url(base_url) {
        return Err(SaveField::BaseUrl);
    }
    let protocol = valid_protocol(&request.protocol).ok_or(SaveField::Protocol)?;
    let model = request.model.trim();
    if !valid_model(model) {
        return Err(SaveField::Model);
    }
    let api_key = match request.api_key.as_deref() {
        None => None,
        Some(raw) => {
            let trimmed = raw.trim();
            if trimmed.is_empty() {
                None
            } else {
                if raw.chars().any(char::is_control)
                    || trimmed.chars().any(char::is_control)
                    || trimmed.len() > MAX_API_KEY_LEN
                {
                    return Err(SaveField::ApiKey);
                }
                Some(trimmed.to_owned())
            }
        }
    };
    Ok(Validated {
        provider: provider.to_owned(),
        base_url: base_url.to_owned(),
        protocol,
        model: model.to_owned(),
        api_key,
    })
}

fn read_limited(path: &Path, limit: u64) -> Limited {
    let file = match fs::File::open(path) {
        Ok(file) => file,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Limited::Missing,
        Err(_) => return Limited::Io,
    };
    let mut reader = file.take(limit.saturating_add(1));
    let mut bytes = Vec::new();
    match reader.read_to_end(&mut bytes) {
        Ok(_) if bytes.len() as u64 > limit => Limited::TooLarge,
        Ok(_) => Limited::Ok(bytes),
        Err(_) => Limited::Io,
    }
}

fn parse_json(bytes: &[u8]) -> Option<Value> {
    let text = std::str::from_utf8(bytes).ok()?;
    serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()
}

fn read_settings(dir: &Path) -> Result<Option<Map<String, Value>>, ReadError> {
    let bytes = match read_limited(&dir.join(SETTINGS_FILE), SETTINGS_LIMIT) {
        Limited::Missing => return Ok(None),
        Limited::TooLarge => return Err(ReadError::Invalid),
        Limited::Io => return Err(ReadError::Io),
        Limited::Ok(bytes) => bytes,
    };
    let value = parse_json(&bytes).ok_or(ReadError::Invalid)?;
    let Value::Object(object) = value else {
        return Err(ReadError::Invalid);
    };
    for key in ["defaultProvider", "defaultModel"] {
        if let Some(field) = object.get(key) {
            if !field.is_string() {
                return Err(ReadError::Invalid);
            }
        }
    }
    Ok(Some(object))
}

fn read_models(dir: &Path) -> Result<Option<Map<String, Value>>, ReadError> {
    let bytes = match read_limited(&dir.join(MODELS_FILE), MODELS_LIMIT) {
        Limited::Missing => return Ok(None),
        Limited::TooLarge => return Err(ReadError::Invalid),
        Limited::Io => return Err(ReadError::Io),
        Limited::Ok(bytes) => bytes,
    };
    let value = parse_json(&bytes).ok_or(ReadError::Invalid)?;
    let Value::Object(object) = value else {
        return Err(ReadError::Invalid);
    };
    if let Some(providers) = object.get("providers") {
        if !providers.is_object() {
            return Err(ReadError::Invalid);
        }
    }
    Ok(Some(object))
}

fn settings_defaults(settings: &Map<String, Value>) -> Option<(String, String)> {
    let provider = settings.get("defaultProvider")?.as_str()?;
    let model = settings.get("defaultModel")?.as_str()?;
    if !valid_provider(provider) || !valid_model(model) {
        return None;
    }
    Some((provider.to_owned(), model.to_owned()))
}

fn load_ready_detail(
    dir: &Path,
) -> Result<(ModelConfigReady, Option<String>), UnavailableReason> {
    let settings = match read_settings(dir) {
        Ok(settings) => settings,
        Err(ReadError::Invalid) => return Err(UnavailableReason::InvalidSettings),
        Err(ReadError::Io) => return Err(UnavailableReason::Io),
    };
    let models = match read_models(dir) {
        Ok(models) => models,
        Err(ReadError::Invalid) => return Err(UnavailableReason::InvalidModels),
        Err(ReadError::Io) => return Err(UnavailableReason::Io),
    };
    let defaults = settings.as_ref().and_then(settings_defaults);
    let (provider, model) = defaults.clone().unwrap_or_default();
    let mut ready = ModelConfigReady {
        configured: false,
        provider: provider.clone(),
        model: model.clone(),
        base_url: String::new(),
        protocol: String::new(),
        credential: ModelCredentialState::Missing,
        models: Vec::new(),
    };
    if provider.is_empty() || model.is_empty() {
        return Ok((ready, None));
    }
    let provider_entry = models
        .as_ref()
        .and_then(|models| models.get("providers"))
        .and_then(Value::as_object)
        .and_then(|providers| providers.get(&provider));
    let Some(provider_value) = provider_entry else {
        return Ok((ready, None));
    };
    let entry = provider_value
        .as_object()
        .ok_or(UnavailableReason::InvalidModels)?;
    let model_values = match entry.get("models") {
        None => None,
        Some(Value::Array(items)) => Some(items),
        Some(_) => return Err(UnavailableReason::InvalidModels),
    };
    let raw_base_url = entry.get("baseUrl").and_then(Value::as_str);
    let raw_api = entry.get("api").and_then(Value::as_str);
    let raw_api_key = entry.get("apiKey").and_then(Value::as_str);
    let protocol = match raw_api {
        Some(api) if PROTOCOLS.contains(&api) => api,
        _ => "",
    };
    let mut ids = Vec::new();
    let mut has_model = false;
    if let Some(items) = model_values {
        for item in items {
            let Some(id) = item.get("id").and_then(Value::as_str) else {
                continue;
            };
            if id == model {
                has_model = true;
            }
            if id.is_empty() {
                continue;
            }
            if ids.len() < MAX_MODELS_LIST && !ids.iter().any(|existing| existing == id) {
                ids.push(id.to_owned());
            }
        }
    }
    let configured = raw_base_url.is_some_and(valid_base_url)
        && raw_api.is_some_and(|api| PROTOCOLS.contains(&api))
        && has_model;
    let credential = match raw_api_key {
        Some(CREDENTIAL_PLACEHOLDER) => credential_state(dir, &provider),
        Some(key) if !key.is_empty() => ModelCredentialState::Configured,
        _ => ModelCredentialState::Missing,
    };
    ready.configured = configured;
    ready.base_url = raw_base_url.unwrap_or("").to_owned();
    ready.protocol = protocol.to_owned();
    ready.credential = credential;
    ready.models = ids;
    Ok((ready, raw_api_key.map(str::to_owned)))
}

fn load_ready(dir: &Path) -> Result<ModelConfigReady, UnavailableReason> {
    load_ready_detail(dir).map(|(ready, _)| ready)
}

fn credential_entropy(provider: &str) -> String {
    format!("{CREDENTIAL_BINDING}{provider}")
}

fn credential_path(agent_dir: &Path, provider: &str) -> Option<PathBuf> {
    if !valid_provider(provider) {
        return None;
    }
    Some(
        agent_dir
            .join("credentials")
            .join(format!("model-{provider}.dpapi")),
    )
}

fn credential_state(dir: &Path, provider: &str) -> ModelCredentialState {
    let Some(path) = credential_path(dir, provider) else {
        return ModelCredentialState::Unreadable;
    };
    match read_limited(&path, CREDENTIAL_LIMIT) {
        Limited::Missing => ModelCredentialState::Missing,
        Limited::Io | Limited::TooLarge => ModelCredentialState::Unreadable,
        Limited::Ok(bytes) => match decrypt_credential(&bytes, provider) {
            Ok(_) => ModelCredentialState::HostProtected,
            Err(()) => ModelCredentialState::Unreadable,
        },
    }
}

pub fn credential_for(agent_dir: &Path, provider: &str) -> Option<String> {
    if !agent_dir.is_absolute() || !valid_provider(provider) {
        return None;
    }
    let models = read_models(agent_dir).ok()??;
    let entry = models
        .get("providers")?
        .as_object()?
        .get(provider)?
        .as_object()?;
    if entry.get("apiKey")?.as_str()? != CREDENTIAL_PLACEHOLDER {
        return None;
    }
    let path = credential_path(agent_dir, provider)?;
    match read_limited(&path, CREDENTIAL_LIMIT) {
        Limited::Ok(bytes) => decrypt_credential(&bytes, provider).ok(),
        _ => None,
    }
}

fn protect_credential(provider: &str, api_key: &str) -> Result<Vec<u8>, ()> {
    if !valid_provider(provider)
        || api_key.is_empty()
        || api_key.len() > MAX_API_KEY_LEN
        || api_key.chars().any(char::is_control)
    {
        return Err(());
    }
    let plaintext = format!("{provider}\n{api_key}");
    let entropy = credential_entropy(provider);
    dpapi_protect(plaintext.as_bytes(), entropy.as_bytes())
}

fn decrypt_credential(blob: &[u8], provider: &str) -> Result<String, ()> {
    if !valid_provider(provider) {
        return Err(());
    }
    let entropy = credential_entropy(provider);
    let plaintext = dpapi_unprotect(blob, entropy.as_bytes())?;
    let text = std::str::from_utf8(&plaintext).map_err(|_| ())?;
    let (bound, api_key) = text.split_once('\n').ok_or(())?;
    if bound != provider
        || api_key.is_empty()
        || api_key.len() > MAX_API_KEY_LEN
        || api_key.chars().any(char::is_control)
    {
        return Err(());
    }
    Ok(api_key.to_owned())
}

#[cfg(windows)]
fn dpapi_protect(plaintext: &[u8], entropy: &[u8]) -> Result<Vec<u8>, ()> {
    use windows::Win32::{
        Foundation::{LocalFree, HLOCAL},
        Security::Cryptography::{
            CryptProtectData, CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN,
        },
    };

    let input = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(plaintext.len()).map_err(|_| ())?,
        pbData: plaintext.as_ptr() as *mut u8,
    };
    let entropy_blob = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(entropy.len()).map_err(|_| ())?,
        pbData: entropy.as_ptr() as *mut u8,
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: the input and entropy slices outlive the call. On success Windows
    // returns a LocalAlloc-owned buffer that is copied and always released.
    unsafe {
        CryptProtectData(
            &input,
            None,
            Some(&entropy_blob),
            None,
            None,
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut output,
        )
        .map_err(|_| ())?;
        let result = if output.pbData.is_null() || output.cbData == 0 {
            Err(())
        } else {
            Ok(std::slice::from_raw_parts(output.pbData, output.cbData as usize).to_vec())
        };
        if !output.pbData.is_null() {
            let _ = LocalFree(Some(HLOCAL(output.pbData.cast())));
        }
        if result.as_ref().is_ok_and(|bytes| bytes.is_empty()) {
            Err(())
        } else {
            result
        }
    }
}

#[cfg(windows)]
fn dpapi_unprotect(protected: &[u8], entropy: &[u8]) -> Result<Vec<u8>, ()> {
    use windows::Win32::{
        Foundation::{LocalFree, HLOCAL},
        Security::Cryptography::{
            CryptUnprotectData, CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN,
        },
    };

    if protected.is_empty() || protected.len() as u64 > CREDENTIAL_LIMIT {
        return Err(());
    }
    let input = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(protected.len()).map_err(|_| ())?,
        pbData: protected.as_ptr() as *mut u8,
    };
    let entropy_blob = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(entropy.len()).map_err(|_| ())?,
        pbData: entropy.as_ptr() as *mut u8,
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: the input and entropy slices outlive the call. On success Windows
    // returns a LocalAlloc-owned buffer that is copied and always released.
    unsafe {
        CryptUnprotectData(
            &input,
            None,
            Some(&entropy_blob),
            None,
            None,
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut output,
        )
        .map_err(|_| ())?;
        let result = if output.pbData.is_null() || output.cbData == 0 {
            Err(())
        } else {
            Ok(std::slice::from_raw_parts(output.pbData, output.cbData as usize).to_vec())
        };
        if !output.pbData.is_null() {
            let _ = LocalFree(Some(HLOCAL(output.pbData.cast())));
        }
        result
    }
}

#[cfg(not(windows))]
fn dpapi_protect(_: &[u8], _: &[u8]) -> Result<Vec<u8>, ()> {
    Err(())
}

#[cfg(not(windows))]
fn dpapi_unprotect(_: &[u8], _: &[u8]) -> Result<Vec<u8>, ()> {
    Err(())
}

fn atomic_write(path: &Path, bytes: &[u8]) -> Result<(), ()> {
    use std::io::Write;

    let parent = path.parent().ok_or(())?;
    let name = path.file_name().and_then(|name| name.to_str()).ok_or(())?;
    let temporary = parent.join(format!(".{name}.{}.tmp", Uuid::new_v4()));
    let result = (|| -> std::io::Result<()> {
        let mut file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        fs::rename(&temporary, path)?;
        Ok(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temporary);
        return Err(());
    }
    Ok(())
}

fn serialize_json(value: &Value) -> Result<Vec<u8>, ()> {
    let mut bytes = serde_json::to_vec_pretty(value).map_err(|_| ())?;
    bytes.push(b'\n');
    Ok(bytes)
}

fn update_models(root: &mut Value, request: &Validated) -> Result<(), SaveFailureReason> {
    let root_object = root
        .as_object_mut()
        .ok_or(SaveFailureReason::InvalidConfig)?;
    let providers_value = root_object
        .entry("providers")
        .or_insert_with(|| Value::Object(Map::new()));
    let providers = providers_value
        .as_object_mut()
        .ok_or(SaveFailureReason::InvalidConfig)?;
    let provider_value = providers
        .entry(request.provider.clone())
        .or_insert_with(|| {
            let mut provider = Map::new();
            provider.insert("name".into(), Value::String(request.provider.clone()));
            Value::Object(provider)
        });
    let provider = provider_value
        .as_object_mut()
        .ok_or(SaveFailureReason::InvalidConfig)?;
    for key in ["baseUrl", "api", "apiKey"] {
        if let Some(value) = provider.get(key) {
            if !value.is_string() {
                return Err(SaveFailureReason::InvalidConfig);
            }
        }
    }
    if let Some(models) = provider.get("models") {
        if !models.is_array() {
            return Err(SaveFailureReason::InvalidConfig);
        }
    }
    provider.insert(
        "baseUrl".into(),
        Value::String(request.base_url.clone()),
    );
    provider.insert(
        "api".into(),
        Value::String(request.protocol.to_owned()),
    );
    if request.api_key.is_some() {
        provider.insert(
            "apiKey".into(),
            Value::String(CREDENTIAL_PLACEHOLDER.to_owned()),
        );
    }
    let models_value = provider
        .entry("models")
        .or_insert_with(|| Value::Array(Vec::new()));
    let entries = models_value
        .as_array_mut()
        .ok_or(SaveFailureReason::InvalidConfig)?;
    let exists = entries.iter().any(|entry| {
        entry.as_object().and_then(|model| model.get("id")).and_then(Value::as_str)
            == Some(request.model.as_str())
    });
    if !exists {
        let mut model = Map::new();
        model.insert("id".into(), Value::String(request.model.clone()));
        model.insert("name".into(), Value::String(request.model.clone()));
        entries.push(Value::Object(model));
    }
    Ok(())
}

pub fn get() -> ModelConfigView {
    let Some(dir) = agent_dir() else {
        return ModelConfigView::Unavailable {
            reason: UnavailableReason::AgentDir,
        };
    };
    match load_ready(&dir) {
        Ok(ready) => ModelConfigView::Ready(ready),
        Err(reason) => ModelConfigView::Unavailable { reason },
    }
}

pub fn save(request: SaveRequest) -> ModelConfigSaveResult {
    let validated = match validate_request(&request) {
        Ok(validated) => validated,
        Err(field) => return ModelConfigSaveResult::Invalid { field },
    };
    let Some(dir) = agent_dir() else {
        return save_failed(SaveFailureReason::AgentDir);
    };
    if !dir.is_absolute() {
        return save_failed(SaveFailureReason::AgentDir);
    }
    let settings = match read_settings(&dir) {
        Ok(Some(settings)) => settings,
        Ok(None) => Map::new(),
        Err(ReadError::Invalid) => return save_failed(SaveFailureReason::InvalidConfig),
        Err(ReadError::Io) => return save_failed(SaveFailureReason::Io),
    };
    let models = match read_models(&dir) {
        Ok(Some(models)) => models,
        Ok(None) => Map::new(),
        Err(ReadError::Invalid) => return save_failed(SaveFailureReason::InvalidConfig),
        Err(ReadError::Io) => return save_failed(SaveFailureReason::Io),
    };

    let mut settings_value = Value::Object(settings);
    {
        let settings = settings_value
            .as_object_mut()
            .ok_or(SaveFailureReason::InvalidConfig)
            .err()
            .map(|reason| save_failed(reason));
        if let Some(failure) = settings {
            return failure;
        }
        let settings = settings_value.as_object_mut().expect("settings object");
        settings.insert(
            "defaultProvider".into(),
            Value::String(validated.provider.clone()),
        );
        settings.insert(
            "defaultModel".into(),
            Value::String(validated.model.clone()),
        );
    }
    let mut models_value = Value::Object(models);
    if let Err(reason) = update_models(&mut models_value, &validated) {
        return save_failed(reason);
    }
    let models_bytes = match serialize_json(&models_value) {
        Ok(bytes) => bytes,
        Err(()) => return save_failed(SaveFailureReason::InvalidConfig),
    };
    let settings_bytes = match serialize_json(&settings_value) {
        Ok(bytes) => bytes,
        Err(()) => return save_failed(SaveFailureReason::InvalidConfig),
    };

    let protected = match validated.api_key.as_deref() {
        Some(api_key) => match protect_credential(&validated.provider, api_key) {
            Ok(bytes) => Some(bytes),
            Err(()) => return save_failed(SaveFailureReason::Credential),
        },
        None => None,
    };
    if fs::create_dir_all(&dir).is_err() {
        return save_failed(SaveFailureReason::Io);
    }
    let credential_updated = protected.is_some();
    if let Some(bytes) = protected {
        let credentials = dir.join("credentials");
        if fs::create_dir_all(&credentials).is_err() {
            return save_failed(SaveFailureReason::Io);
        }
        let Some(path) = credential_path(&dir, &validated.provider) else {
            return save_failed(SaveFailureReason::Credential);
        };
        if atomic_write(&path, &bytes).is_err() {
            return save_failed(SaveFailureReason::Io);
        }
    }
    if atomic_write(&dir.join(MODELS_FILE), &models_bytes).is_err() {
        return save_failed(SaveFailureReason::Io);
    }
    if atomic_write(&dir.join(SETTINGS_FILE), &settings_bytes).is_err() {
        return save_failed(SaveFailureReason::Io);
    }
    let config = match load_ready(&dir) {
        Ok(config) if config.configured => config,
        Ok(_) => return save_failed(SaveFailureReason::InvalidConfig),
        Err(UnavailableReason::AgentDir) => return save_failed(SaveFailureReason::AgentDir),
        Err(UnavailableReason::Io) => return save_failed(SaveFailureReason::Io),
        Err(_) => return save_failed(SaveFailureReason::InvalidConfig),
    };
    ModelConfigSaveResult::Saved {
        config: ModelConfigSnapshot {
            state: ReadyState::Ready,
            config,
        },
        credential_updated,
    }
}

pub fn test_connection() -> ModelConfigTestResult {
    let Some(dir) = agent_dir() else {
        return ModelConfigTestResult::Unavailable;
    };
    if !dir.is_absolute() {
        return ModelConfigTestResult::Unavailable;
    }
    let (ready, api_key) = match load_ready_detail(&dir) {
        Ok(value) => value,
        Err(UnavailableReason::AgentDir) => return ModelConfigTestResult::Unavailable,
        Err(UnavailableReason::Io) => return ModelConfigTestResult::Failed,
        Err(UnavailableReason::InvalidSettings | UnavailableReason::InvalidModels) => {
            return ModelConfigTestResult::Unconfigured;
        }
    };
    if !ready.configured {
        return ModelConfigTestResult::Unconfigured;
    }
    let credential = if api_key.as_deref() == Some(CREDENTIAL_PLACEHOLDER) {
        match credential_for(&dir, &ready.provider) {
            Some(credential) => Some(credential),
            None => return ModelConfigTestResult::Unconfigured,
        }
    } else {
        None
    };
    let Ok(exe) = env::current_exe().and_then(fs::canonicalize) else {
        return ModelConfigTestResult::Unavailable;
    };
    let Some(package) = exe.parent() else {
        return ModelConfigTestResult::Unavailable;
    };
    let project = env::temp_dir().join(format!("embit-model-test-{}", Uuid::new_v4()));
    if fs::create_dir_all(&project).is_err() {
        return ModelConfigTestResult::Unavailable;
    }
    struct Cleanup(PathBuf);
    impl Drop for Cleanup {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }
    let sessions = project.join("sessions");
    if fs::create_dir_all(&sessions).is_err() {
        return ModelConfigTestResult::Unavailable;
    }
    let _cleanup = Cleanup(project.clone());
    let session = Uuid::new_v4().to_string();
    let started = Instant::now();
    let result = runner::run_with_timeout_session(
        package,
        &project,
        &dir,
        &session,
        &ready.provider,
        &ready.model,
        TEST_PROMPT,
        credential.as_deref(),
        Some(&sessions),
        TEST_TIMEOUT,
    );
    let elapsed_ms = u64::try_from(started.elapsed().as_millis())
        .unwrap_or(u64::MAX)
        .min(9_007_199_254_740_991);
    match result {
        Ok(text) => {
            let trimmed = text.trim();
            if trimmed.is_empty() {
                ModelConfigTestResult::Failed
            } else {
                ModelConfigTestResult::Ok {
                    text: trimmed.chars().take(MAX_TEST_TEXT_CHARS).collect(),
                    elapsed_ms,
                }
            }
        }
        Err(runner::RunError::Unavailable) => ModelConfigTestResult::Unavailable,
        Err(runner::RunError::Failed) => ModelConfigTestResult::Failed,
        Err(runner::RunError::Unknown) => ModelConfigTestResult::Unknown,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::sync::{Mutex, MutexGuard};

    static ENV_LOCK: Mutex<()> = Mutex::new(());

    struct Isolated {
        _guard: MutexGuard<'static, ()>,
        previous: Option<std::ffi::OsString>,
        dir: PathBuf,
    }

    impl Isolated {
        fn new() -> Self {
            let guard = ENV_LOCK.lock().unwrap_or_else(|error| error.into_inner());
            let previous = env::var_os("EMBIT_CODING_AGENT_DIR");
            let dir = env::temp_dir().join(format!("Embit-model-test-{}", Uuid::new_v4()));
            env::set_var("EMBIT_CODING_AGENT_DIR", &dir);
            Self {
                _guard: guard,
                previous,
                dir,
            }
        }

        fn write(&self, name: &str, bytes: &[u8]) {
            fs::create_dir_all(&self.dir).unwrap();
            fs::write(self.dir.join(name), bytes).unwrap();
        }
    }

    impl Drop for Isolated {
        fn drop(&mut self) {
            match &self.previous {
                Some(value) => env::set_var("EMBIT_CODING_AGENT_DIR", value),
                None => env::remove_var("EMBIT_CODING_AGENT_DIR"),
            }
            let _ = fs::remove_dir_all(&self.dir);
        }
    }

    fn request(
        provider: &str,
        base_url: &str,
        protocol: &str,
        model: &str,
        api_key: Option<&str>,
    ) -> SaveRequest {
        SaveRequest {
            provider: provider.to_owned(),
            base_url: base_url.to_owned(),
            protocol: protocol.to_owned(),
            model: model.to_owned(),
            api_key: api_key.map(str::to_owned),
        }
    }

    fn files(directory: &Path, out: &mut Vec<PathBuf>) {
        let Ok(entries) = fs::read_dir(directory) else {
            return;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                files(&path, out);
            } else {
                out.push(path);
            }
        }
    }

    fn assert_no_bytes(haystack: &[u8], needle: &[u8]) {
        assert!(!haystack.windows(needle.len()).any(|window| window == needle));
    }

    #[test]
    fn empty_directory_is_ready_and_unconfigured() {
        let isolated = Isolated::new();
        let view = get();
        let value = serde_json::to_value(&view).unwrap();
        assert_eq!(value, json!({
            "state": "ready",
            "configured": false,
            "provider": "",
            "model": "",
            "baseUrl": "",
            "protocol": "",
            "credential": "missing",
            "models": [],
        }));
        assert!(!isolated.dir.exists());
        assert_eq!(test_connection(), ModelConfigTestResult::Unconfigured);
        assert_eq!(credential_for(&isolated.dir, "embit"), None);
    }

    #[test]
    fn corrupt_settings_and_models_refuse_save_without_writing() {
        let isolated = Isolated::new();
        let broken = b"{broken";
        isolated.write(SETTINGS_FILE, broken);
        assert_eq!(
            get(),
            ModelConfigView::Unavailable {
                reason: UnavailableReason::InvalidSettings
            }
        );
        let result = save(request(
            "embit",
            "https://api.example.com/v1",
            "openai-completions",
            "gpt-test",
            Some("sk-secret"),
        ));
        assert_eq!(
            result,
            ModelConfigSaveResult::Failed {
                reason: SaveFailureReason::InvalidConfig
            }
        );
        assert_eq!(fs::read(isolated.dir.join(SETTINGS_FILE)).unwrap(), broken);
        assert!(!isolated.dir.join(MODELS_FILE).exists());
        assert!(!isolated.dir.join("credentials").exists());

        isolated.write(SETTINGS_FILE, b"{}");
        let broken_models = b"{\"providers\":[]}";
        isolated.write(MODELS_FILE, broken_models);
        assert_eq!(
            get(),
            ModelConfigView::Unavailable {
                reason: UnavailableReason::InvalidModels
            }
        );
        assert_eq!(
            save(request(
                "embit",
                "https://api.example.com/v1",
                "openai-completions",
                "gpt-test",
                Some("sk-secret"),
            )),
            ModelConfigSaveResult::Failed {
                reason: SaveFailureReason::InvalidConfig
            }
        );
        assert_eq!(fs::read(isolated.dir.join(SETTINGS_FILE)).unwrap(), b"{}");
        assert_eq!(
            fs::read(isolated.dir.join(MODELS_FILE)).unwrap(),
            broken_models
        );
        assert!(!isolated.dir.join("credentials").exists());
        assert_eq!(test_connection(), ModelConfigTestResult::Unconfigured);
    }

    #[test]
    fn save_with_api_key_uses_dpapi_and_redacts_secret() {
        let isolated = Isolated::new();
        let secret = "sk-secret-value-123";
        let result = save(request(
            "embit",
            "https://api.example.com/v1",
            "openai-completions",
            "gpt-test",
            Some(secret),
        ));
        let ModelConfigSaveResult::Saved {
            config,
            credential_updated,
        } = &result
        else {
            panic!("expected saved result: {result:?}");
        };
        assert!(*credential_updated);
        assert!(config.config.configured);
        assert_eq!(config.state, ReadyState::Ready);
        assert_eq!(config.config.provider, "embit");
        assert_eq!(config.config.model, "gpt-test");
        assert_eq!(config.config.base_url, "https://api.example.com/v1");
        assert_eq!(config.config.protocol, "openai-completions");
        assert_eq!(config.config.credential, ModelCredentialState::HostProtected);
        assert_eq!(config.config.models, vec!["gpt-test".to_owned()]);

        let serialized = serde_json::to_string(&result).unwrap();
        assert!(!serialized.contains(secret));
        let value = serde_json::to_value(&result).unwrap();
        let keys: Vec<&str> = value.as_object().unwrap().keys().map(String::as_str).collect();
        assert_eq!(keys.len(), 3);
        assert!(value.as_object().unwrap().contains_key("state"));
        assert_eq!(value["state"], "saved");
        assert_eq!(value["credentialUpdated"], true);
        let config_keys: Vec<&str> = value["config"]
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        assert_eq!(config_keys.len(), 8);
        assert_eq!(value["config"]["state"], "ready");
        assert_eq!(value["config"]["configured"], true);
        assert_eq!(value["config"]["credential"], "host-protected");
        assert!(!value["config"].to_string().contains(secret));

        let settings: Value =
            serde_json::from_slice(&fs::read(isolated.dir.join(SETTINGS_FILE)).unwrap()).unwrap();
        assert_eq!(settings["defaultProvider"], "embit");
        assert_eq!(settings["defaultModel"], "gpt-test");
        let models: Value =
            serde_json::from_slice(&fs::read(isolated.dir.join(MODELS_FILE)).unwrap()).unwrap();
        let provider = &models["providers"]["embit"];
        assert_eq!(provider["baseUrl"], "https://api.example.com/v1");
        assert_eq!(provider["api"], "openai-completions");
        assert_eq!(provider["apiKey"], "$EMBIT_MODEL_API_KEY");
        assert_eq!(
            provider["models"],
            json!([{ "id": "gpt-test", "name": "gpt-test" }])
        );
        assert!(!models.to_string().contains(secret));
        assert!(!settings.to_string().contains(secret));

        let credential_path = isolated.dir.join("credentials/model-embit.dpapi");
        assert!(credential_path.is_file());
        let mut all = Vec::new();
        files(&isolated.dir, &mut all);
        for path in &all {
            let bytes = fs::read(path).unwrap();
            assert_no_bytes(&bytes, secret.as_bytes());
        }

        let view = get();
        let view_value = serde_json::to_value(&view).unwrap();
        assert_eq!(view_value["state"], "ready");
        assert_eq!(view_value["configured"], true);
        assert_eq!(view_value["credential"], "host-protected");
        assert!(!view_value.to_string().contains(secret));
        assert_eq!(credential_for(&isolated.dir, "embit").as_deref(), Some(secret));
        assert_eq!(credential_for(&isolated.dir, "other"), None);

        let protected = fs::read(&credential_path).unwrap();
        assert_eq!(decrypt_credential(&protected, "embit").unwrap(), secret);
        assert!(decrypt_credential(&protected, "other").is_err());
        assert_eq!(
            decrypt_credential(&protect_credential("embit", secret).unwrap(), "embit").unwrap(),
            secret
        );
    }

    #[test]
    fn save_without_api_key_keeps_stored_credential() {
        let isolated = Isolated::new();
        let secret = "sk-keep-me";
        assert!(matches!(
            save(request(
                "embit",
                "https://api.example.com/v1",
                "openai-completions",
                "gpt-one",
                Some(secret),
            )),
            ModelConfigSaveResult::Saved { credential_updated: true, .. }
        ));
        let result = save(request(
            "embit",
            "https://api.example.com/v2",
            "openai-responses",
            "gpt-two",
            None,
        ));
        let ModelConfigSaveResult::Saved {
            config,
            credential_updated,
        } = result
        else {
            panic!("expected second save to succeed");
        };
        assert!(!credential_updated);
        assert_eq!(config.config.model, "gpt-two");
        assert_eq!(config.config.credential, ModelCredentialState::HostProtected);
        assert_eq!(
            config.config.models,
            vec!["gpt-one".to_owned(), "gpt-two".to_owned()]
        );
        let models: Value =
            serde_json::from_slice(&fs::read(isolated.dir.join(MODELS_FILE)).unwrap()).unwrap();
        assert_eq!(
            models["providers"]["embit"]["apiKey"],
            "$EMBIT_MODEL_API_KEY"
        );
        assert_eq!(credential_for(&isolated.dir, "embit").as_deref(), Some(secret));
        assert_eq!(test_connection(), ModelConfigTestResult::Unavailable);
    }

    #[test]
    fn save_preserves_unknown_fields_and_other_providers() {
        let isolated = Isolated::new();
        isolated.write(
            SETTINGS_FILE,
            json!({
                "theme": "dark",
                "defaultProvider": "old",
                "defaultModel": "old-model",
                "nested": { "keep": true }
            })
            .to_string()
            .as_bytes(),
        );
        isolated.write(
            MODELS_FILE,
            json!({
                "version": 3,
                "providers": {
                    "other": {
                        "baseUrl": "https://other.example.com/v1",
                        "api": "openai-completions",
                        "models": [{ "id": "other-model" }]
                    },
                    "embit": {
                        "name": "Custom Name",
                        "headers": { "X-Test": "1" },
                        "apiKey": "literal-key",
                        "models": [
                            { "id": "gpt-test", "name": "Keep Name", "contextWindow": 8192 },
                            { "id": "old-model", "name": "Old" }
                        ]
                    }
                }
            })
            .to_string()
            .as_bytes(),
        );
        let result = save(request(
            "embit",
            "https://api.example.com/v1",
            "anthropic-messages",
            "gpt-test",
            None,
        ));
        let ModelConfigSaveResult::Saved {
            config,
            credential_updated,
        } = result
        else {
            panic!("expected saved result");
        };
        assert!(!credential_updated);
        assert_eq!(config.config.credential, ModelCredentialState::Configured);
        assert_eq!(
            config.config.models,
            vec!["gpt-test".to_owned(), "old-model".to_owned()]
        );
        let settings: Value =
            serde_json::from_slice(&fs::read(isolated.dir.join(SETTINGS_FILE)).unwrap()).unwrap();
        assert_eq!(settings["theme"], "dark");
        assert_eq!(settings["nested"]["keep"], true);
        assert_eq!(settings["defaultProvider"], "embit");
        assert_eq!(settings["defaultModel"], "gpt-test");
        let models: Value =
            serde_json::from_slice(&fs::read(isolated.dir.join(MODELS_FILE)).unwrap()).unwrap();
        assert_eq!(models["version"], 3);
        assert_eq!(
            models["providers"]["other"]["models"],
            json!([{ "id": "other-model" }])
        );
        let provider = &models["providers"]["embit"];
        assert_eq!(provider["name"], "Custom Name");
        assert_eq!(provider["headers"]["X-Test"], "1");
        assert_eq!(provider["apiKey"], "literal-key");
        assert_eq!(provider["api"], "anthropic-messages");
        assert_eq!(provider["baseUrl"], "https://api.example.com/v1");
        assert_eq!(provider["models"][0]["name"], "Keep Name");
        assert_eq!(provider["models"][0]["contextWindow"], 8192);
        assert_eq!(provider["models"].as_array().unwrap().len(), 2);
        assert_eq!(credential_for(&isolated.dir, "embit"), None);
    }

    #[test]
    fn invalid_requests_report_exact_field() {
        let isolated = Isolated::new();
        let cases = [
            (
                request("-bad", "https://api.example.com/v1", "openai-completions", "gpt", None),
                SaveField::Provider,
            ),
            (
                request("embit", "ftp://api.example.com/v1", "openai-completions", "gpt", None),
                SaveField::BaseUrl,
            ),
            (
                request("embit", "https://user@api.example.com/v1", "openai-completions", "gpt", None),
                SaveField::BaseUrl,
            ),
            (
                request("embit", "https://api.example.com/v1#frag", "openai-completions", "gpt", None),
                SaveField::BaseUrl,
            ),
            (
                request("embit", "https://api.example.com/v1", "bogus", "gpt", None),
                SaveField::Protocol,
            ),
            (
                request("embit", "https://api.example.com/v1", "openai-completions", "-gpt", None),
                SaveField::Model,
            ),
            (
                request("embit", "https://api.example.com/v1", "openai-completions", "gpt model", None),
                SaveField::Model,
            ),
            (
                request(
                    "embit",
                    "https://api.example.com/v1",
                    "openai-completions",
                    "gpt",
                    Some("line1\nline2"),
                ),
                SaveField::ApiKey,
            ),
        ];
        for (request_value, field) in cases {
            assert_eq!(
                save(request_value),
                ModelConfigSaveResult::Invalid { field }
            );
        }
        let long_key = "a".repeat(MAX_API_KEY_LEN + 1);
        assert_eq!(
            save(request(
                "embit",
                "https://api.example.com/v1",
                "openai-completions",
                "gpt",
                Some(&long_key),
            )),
            ModelConfigSaveResult::Invalid {
                field: SaveField::ApiKey
            }
        );
        assert!(!isolated.dir.exists());
        let _ = save(request(
            "embit",
            "https://api.example.com/v1",
            "openai-completions",
            "gpt",
            Some("   "),
        ));
        assert!(!isolated.dir.join("credentials").exists());
    }

    #[test]
    fn unusable_credential_is_reported_and_can_be_replaced() {
        let isolated = Isolated::new();
        isolated.write(
            SETTINGS_FILE,
            br#"{"defaultProvider":"embit","defaultModel":"gpt-test"}"#,
        );
        isolated.write(
            MODELS_FILE,
            json!({
                "providers": {
                    "embit": {
                        "baseUrl": "https://api.example.com/v1",
                        "api": "openai-completions",
                        "apiKey": "$EMBIT_MODEL_API_KEY",
                        "models": [{ "id": "gpt-test", "name": "gpt-test" }]
                    }
                }
            })
            .to_string()
            .as_bytes(),
        );
        fs::create_dir_all(isolated.dir.join("credentials")).unwrap();
        fs::write(isolated.dir.join("credentials/model-embit.dpapi"), b"corrupt").unwrap();
        let view = get();
        let ModelConfigView::Ready(config) = view else {
            panic!("expected ready view");
        };
        assert!(config.configured);
        assert_eq!(config.credential, ModelCredentialState::Unreadable);
        assert_eq!(credential_for(&isolated.dir, "embit"), None);
        assert_eq!(test_connection(), ModelConfigTestResult::Unconfigured);

        let result = save(request(
            "embit",
            "https://api.example.com/v1",
            "openai-completions",
            "gpt-test",
            Some("sk-new-secret"),
        ));
        let ModelConfigSaveResult::Saved {
            config,
            credential_updated,
        } = result
        else {
            panic!("expected saved result");
        };
        assert!(credential_updated);
        assert_eq!(config.config.credential, ModelCredentialState::HostProtected);
        assert_eq!(
            credential_for(&isolated.dir, "embit").as_deref(),
            Some("sk-new-secret")
        );
    }

    #[test]
    fn invalid_current_provider_shape_is_not_configured() {
        let isolated = Isolated::new();
        isolated.write(
            SETTINGS_FILE,
            br#"{"defaultProvider":"embit","defaultModel":"gpt-test"}"#,
        );
        isolated.write(
            MODELS_FILE,
            br#"{"providers":{"embit":{"baseUrl":"https://api.example.com/v1","api":"openai-completions","models":"bad"}}}"#,
        );
        assert_eq!(
            get(),
            ModelConfigView::Unavailable {
                reason: UnavailableReason::InvalidModels
            }
        );
        isolated.write(
            MODELS_FILE,
            br#"{"providers":{"embit":"not-an-object"}}"#,
        );
        assert_eq!(
            get(),
            ModelConfigView::Unavailable {
                reason: UnavailableReason::InvalidModels
            }
        );
        isolated.write(SETTINGS_FILE, br#"{"defaultProvider":42}"#);
        assert_eq!(
            get(),
            ModelConfigView::Unavailable {
                reason: UnavailableReason::InvalidSettings
            }
        );
    }
}
