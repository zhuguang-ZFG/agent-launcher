use serde_json::Value;
use std::path::Path;

const MAX_ANSWER: usize = 262_144;

#[cfg(windows)]
mod process {
    use super::RunError;
    use std::{
        io::{Read, Write},
        os::windows::{
            io::{AsRawHandle, FromRawHandle, OwnedHandle},
            process::CommandExt,
        },
        process::{Child, Command, Stdio},
        thread,
        time::{Duration, Instant},
    };
    use windows::Win32::{
        Foundation::HANDLE,
        System::{
            Diagnostics::ToolHelp::{
                CreateToolhelp32Snapshot, Thread32First, Thread32Next, TH32CS_SNAPTHREAD,
                THREADENTRY32,
            },
            JobObjects::{
                AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation,
                SetInformationJobObject, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
                JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
            Threading::{
                GetProcessIdOfThread, OpenThread, ResumeThread, CREATE_NO_WINDOW, CREATE_SUSPENDED,
                THREAD_QUERY_LIMITED_INFORMATION, THREAD_SUSPEND_RESUME,
            },
        },
    };

    // A suspended child cannot start Pi outside our job before assignment.
    fn start(child: &Child) -> windows::core::Result<OwnedHandle> {
        // SAFETY: each successful creation transfers one owned handle. All borrowed
        // handles and the limits structure stay live for the respective Win32 calls.
        unsafe {
            let job = OwnedHandle::from_raw_handle(CreateJobObjectW(None, None)?.0);
            let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            let handle = HANDLE(job.as_raw_handle());
            SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformation,
                std::ptr::from_ref(&limits).cast(),
                size_of_val(&limits) as u32,
            )?;
            AssignProcessToJobObject(handle, HANDLE(child.as_raw_handle()))?;
            let snapshot =
                OwnedHandle::from_raw_handle(CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0)?.0);
            let snapshot = HANDLE(snapshot.as_raw_handle());
            let mut entry = THREADENTRY32 {
                dwSize: size_of::<THREADENTRY32>() as u32,
                ..Default::default()
            };
            Thread32First(snapshot, &mut entry)?;
            while entry.th32OwnerProcessID != child.id() {
                Thread32Next(snapshot, &mut entry)?;
            }
            let thread = OwnedHandle::from_raw_handle(
                OpenThread(
                    THREAD_SUSPEND_RESUME | THREAD_QUERY_LIMITED_INFORMATION,
                    false,
                    entry.th32ThreadID,
                )?
                .0,
            );
            let thread = HANDLE(thread.as_raw_handle());
            if GetProcessIdOfThread(thread) != child.id() || ResumeThread(thread) != 1 {
                return Err(windows::core::Error::from_thread());
            }
            Ok(job)
        }
    }

    const MAX_STREAM: u64 = 16 * 1024 * 1024;

    pub(super) fn exchange(
        mut command: Command,
        prompt: &str,
        timeout: Duration,
    ) -> Result<Vec<u8>, RunError> {
        let mut child = command
            .creation_flags((CREATE_NO_WINDOW | CREATE_SUSPENDED).0)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|_| RunError::Unavailable)?;
        let job = start(&child).map_err(|_| {
            let _ = child.kill();
            let _ = child.wait();
            RunError::Unavailable
        })?;
        let mut input = child.stdin.take().ok_or(RunError::Unknown)?;
        let output = child.stdout.take().ok_or(RunError::Unknown)?;
        let bytes = prompt.as_bytes().to_owned();
        let writer = thread::Builder::new()
            .spawn(move || input.write_all(&bytes))
            .map_err(|_| RunError::Unknown)?;
        let reader = thread::Builder::new()
            .spawn(move || {
                let mut data = Vec::new();
                output
                    .take(MAX_STREAM + 1)
                    .read_to_end(&mut data)
                    .map_err(|_| RunError::Unknown)?;
                if data.len() as u64 > MAX_STREAM {
                    return Err(RunError::Unknown);
                }
                Ok(data)
            })
            .map_err(|_| RunError::Unknown)?;
        let deadline = Instant::now() + timeout;
        let mut data = None;
        let mut reader = Some(reader);
        let status = loop {
            if let Some(status) = child.try_wait().map_err(|_| RunError::Unknown)? {
                break status;
            }
            if Instant::now() >= deadline {
                return Err(RunError::Unknown);
            }
            if reader.as_ref().is_some_and(|r| r.is_finished()) {
                data = Some(
                    reader
                        .take()
                        .unwrap()
                        .join()
                        .map_err(|_| RunError::Unknown)??,
                );
            }
            thread::sleep(Duration::from_millis(25));
        };
        drop(job);
        if !status.success() {
            // Even exit 1 can follow an accepted request.
            return Err(RunError::Unknown);
        }
        writer
            .join()
            .map_err(|_| RunError::Unknown)?
            .map_err(|_| RunError::Unknown)?;
        match reader {
            Some(reader) => reader.join().map_err(|_| RunError::Unknown)?,
            None => data.ok_or(RunError::Unknown),
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum RunError {
    Unavailable,
    Failed,
    Unknown,
}

#[cfg(windows)]
pub fn run(
    package: &Path,
    project: &Path,
    agent_dir: &Path,
    session: &str,
    provider: &str,
    model: &str,
    prompt: &str,
) -> Result<String, RunError> {
    let credential = crate::model::credential_for(agent_dir, provider);
    run_with_timeout(
        package,
        project,
        agent_dir,
        session,
        provider,
        model,
        prompt,
        credential.as_deref(),
        std::time::Duration::from_secs(300),
    )
}

#[cfg(windows)]
fn node_package_path(path: &Path) -> std::path::PathBuf {
    let Some(text) = path.to_str() else {
        return path.to_path_buf();
    };
    if let Some(unc) = text.strip_prefix(r"\\?\UNC\") {
        return std::path::PathBuf::from(format!(r"\\{unc}"));
    }
    if let Some(rest) = text.strip_prefix(r"\\?\") {
        return std::path::PathBuf::from(rest);
    }
    path.to_path_buf()
}

#[cfg(windows)]
pub fn run_with_timeout(
    package: &Path,
    project: &Path,
    agent_dir: &Path,
    session: &str,
    provider: &str,
    model: &str,
    prompt: &str,
    credential: Option<&str>,
    timeout: std::time::Duration,
) -> Result<String, RunError> {
    run_with_timeout_session(
        package, project, agent_dir, session, provider, model, prompt, credential, None, timeout,
    )
}

#[cfg(windows)]
pub fn run_with_timeout_session(
    package: &Path,
    project: &Path,
    agent_dir: &Path,
    session: &str,
    provider: &str,
    model: &str,
    prompt: &str,
    credential: Option<&str>,
    session_dir: Option<&Path>,
    timeout: std::time::Duration,
) -> Result<String, RunError> {
    let package = node_package_path(package);
    let package = package.as_path();
    let node = package.join("runtime/node.exe");
    let entry = package.join("app/bin/embit.mjs");
    if !package.is_absolute()
        || !project.is_absolute()
        || !agent_dir.is_absolute()
        || session_dir.is_some_and(|dir| !dir.is_absolute())
        || !node.is_file()
        || !entry.is_file()
        || !project.is_dir()
        || !agent_dir.is_dir()
        || [provider, model]
            .iter()
            .any(|s| s.trim().is_empty() || s.starts_with('-'))
        || uuid::Uuid::parse_str(session).is_err()
    {
        return Err(RunError::Unavailable);
    }
    if prompt.trim().is_empty() || prompt.len() > 12_000 {
        return Err(RunError::Failed);
    }
    let default_sessions = agent_dir.join("sessions");
    let sessions = session_dir.unwrap_or(default_sessions.as_path());
    let mut command = std::process::Command::new(node);
    command
        .current_dir(project)
        .arg(entry)
        .args([
            "--print",
            "--mode",
            "json",
            "--stdin-raw",
            "--runtime-mode",
            "ask",
            "--session-id",
            session,
            "--provider",
            provider,
            "--model",
            model,
        ])
        .env_remove("NODE_OPTIONS")
        .env_remove("NODE_PATH")
        .env_remove("EMBIT_PI_BUNDLE")
        .env_remove("CHIPDECK_PI_BUNDLE")
        .env("EMBIT_CLI_RUNTIME_ROOT", package.join("runtime"))
        .env("EMBIT_CODING_AGENT_DIR", agent_dir)
        .env("CHIPDECK_CODING_AGENT_DIR", agent_dir)
        .env("EMBIT_SESSION_DIR", sessions)
        .env("EMBIT_CODING_AGENT_SESSION_DIR", sessions)
        .env("PI_SKIP_VERSION_CHECK", "1");
    if let Some(credential) = credential {
        if credential.is_empty() || credential.chars().any(char::is_control) {
            return Err(RunError::Failed);
        }
        command.env("EMBIT_MODEL_API_KEY", credential);
    }
    let stream = process::exchange(command, prompt, timeout)?;
    answer(&stream, session)
}

#[cfg(not(windows))]
pub fn run(
    _: &Path, _: &Path, _: &Path, _: &str, _: &str, _: &str, _: &str,
) -> Result<String, RunError> {
    Err(RunError::Unavailable)
}

#[cfg(not(windows))]
pub fn run_with_timeout(
    _: &Path,
    _: &Path,
    _: &Path,
    _: &str,
    _: &str,
    _: &str,
    _: &str,
    _: Option<&str>,
    _: std::time::Duration,
) -> Result<String, RunError> {
    Err(RunError::Unavailable)
}

#[cfg(not(windows))]
pub fn run_with_timeout_session(
    _: &Path,
    _: &Path,
    _: &Path,
    _: &str,
    _: &str,
    _: &str,
    _: &str,
    _: Option<&str>,
    _: Option<&Path>,
    _: std::time::Duration,
) -> Result<String, RunError> {
    Err(RunError::Unavailable)
}

// Print mode may exit successfully even for a failed or truncated model response.
fn answer(stdout: &[u8], session: &str) -> Result<String, RunError> {
    let stream = std::str::from_utf8(stdout).map_err(|_| RunError::Unknown)?;
    let mut events = stream
        .lines()
        .filter(|line| !line.trim().is_empty())
        .map(|line| serde_json::from_str::<Value>(line).map_err(|_| RunError::Unknown));
    let header = events.next().ok_or(RunError::Unknown)??;
    if header["type"] != "session" || header["id"] != session {
        return Err(RunError::Unknown);
    }

    let mut last = None;
    let mut finished = false;
    for event in events {
        let mut event = event?;
        match event["type"].as_str().ok_or(RunError::Unknown)? {
            "session" => return Err(RunError::Unknown),
            "agent_start" | "message_start" | "message_update" => {
                finished = false;
                last = None;
            }
            "message_end" => {
                last = Some(event["message"].take());
                finished = false;
            }
            "agent_end" => {
                let final_message = event["messages"]
                    .as_array()
                    .and_then(|messages| messages.last())
                    .ok_or(RunError::Unknown)?;
                if last.as_ref() != Some(final_message) {
                    return Err(RunError::Unknown);
                }
                finished = true;
            }
            _ => {}
        }
    }
    let message = last.filter(|_| finished).ok_or(RunError::Unknown)?;
    if message["role"] != "assistant" {
        return Err(RunError::Unknown);
    }
    match message["stopReason"].as_str() {
        Some("stop") => {}
        Some("error" | "aborted" | "length") => return Err(RunError::Failed),
        _ => return Err(RunError::Unknown),
    }
    let mut text = String::new();
    for part in message["content"].as_array().ok_or(RunError::Unknown)? {
        if part["type"] == "text" {
            let block = part["text"].as_str().ok_or(RunError::Unknown)?;
            if text.len() + block.len() > MAX_ANSWER {
                return Err(RunError::Failed);
            }
            text.push_str(block);
        }
    }
    if text.trim().is_empty() {
        return Err(RunError::Failed);
    }
    Ok(text)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[cfg(windows)]
    #[test]
    fn exchanges_utf8_and_bounds_stalled_children() {
        use std::{io::Read, process::Command, time::Duration};

        const MODE: &str = "EMBIT_TEST_RUNNER_CHILD";
        if let Ok(mode) = std::env::var(MODE) {
            if mode == "wait" {
                std::thread::sleep(Duration::from_secs(30));
            }
            let mut text = String::new();
            std::io::stdin().read_to_string(&mut text).unwrap();
            if mode == "lost" {
                std::process::exit(1);
            }
            assert_eq!(text, "中文\n".repeat(1500));
            return;
        }
        let child = |mode| {
            let mut command = Command::new(std::env::current_exe().unwrap());
            command
                .args([
                    "--exact",
                    "runner::tests::exchanges_utf8_and_bounds_stalled_children",
                ])
                .env(MODE, mode);
            command
        };
        let output = process::exchange(
            child("read"),
            &"中文\n".repeat(1500),
            Duration::from_secs(10),
        )
        .unwrap();
        assert!(String::from_utf8(output).unwrap().contains("1 passed"));
        assert_eq!(
            process::exchange(child("lost"), "test", Duration::from_secs(10)),
            Err(RunError::Unknown)
        );
        assert_eq!(
            process::exchange(child("wait"), "test", Duration::from_millis(200)),
            Err(RunError::Unknown)
        );
    }

    #[cfg(windows)]
    #[test]
    fn normalizes_verbatim_package_paths_for_node() {
        assert_eq!(
            node_package_path(Path::new(r"\\?\D:\Embit\package")),
            std::path::PathBuf::from(r"D:\Embit\package")
        );
        assert_eq!(
            node_package_path(Path::new(r"\\?\UNC\server\share\package")),
            std::path::PathBuf::from(r"\\server\share\package")
        );
        assert_eq!(
            node_package_path(Path::new(r"D:\Embit\package")),
            std::path::PathBuf::from(r"D:\Embit\package")
        );
    }

    fn stream(stop: &str, text: &str) -> Vec<u8> {
        let message = json!({"role":"assistant","stopReason":stop,"content":[
            {"type":"thinking","thinking":"hidden"},
            {"type":"text","text":text}
        ]});
        let events = [
            json!({"type":"session","id":"session-a"}),
            json!({"type":"message_end","message":{"role":"assistant","stopReason":"toolUse"}}),
            json!({"type":"tool_execution_end","result":"diagnostic"}),
            json!({"type":"message_end","message":message}),
            json!({"type":"agent_end","messages":[message]}),
        ];
        events
            .iter()
            .map(Value::to_string)
            .collect::<Vec<_>>()
            .join("\n")
            .into_bytes()
    }

    #[test]
    fn accepts_only_the_final_text_of_the_selected_session() {
        let data = stream("stop", "回答\n第二行");
        assert_eq!(answer(&data, "session-a").unwrap(), "回答\n第二行");
        assert_eq!(answer(&data, "session-b"), Err(RunError::Unknown));
        let unfinished = data.rsplitn(2, |b| *b == b'\n').nth(1).unwrap();
        assert_eq!(answer(unfinished, "session-a"), Err(RunError::Unknown));
        assert_eq!(
            answer(b"diagnostic text", "session-a"),
            Err(RunError::Unknown)
        );
    }

    #[test]
    fn rejects_failed_or_truncated_model_responses_even_with_text() {
        for stop in ["aborted", "error", "length"] {
            assert_eq!(
                answer(&stream(stop, "partial"), "session-a"),
                Err(RunError::Failed)
            );
        }
        assert_eq!(
            answer(&stream("stop", " "), "session-a"),
            Err(RunError::Failed)
        );
        assert_eq!(
            answer(
                &stream("stop", &"中".repeat(MAX_ANSWER / 3 + 1)),
                "session-a"
            ),
            Err(RunError::Failed)
        );
    }
}
