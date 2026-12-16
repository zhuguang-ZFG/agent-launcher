use serde::Serialize;

mod agent;
mod host;
mod model;
mod picker;
mod runner;

fn local(window: &tauri::WebviewWindow) -> bool {
    window.label() == "main" && window.url().is_ok_and(|url| host::trusted_page(&url))
}

#[tauri::command]
async fn project_pick(window: tauri::WebviewWindow) -> agent::Pick {
    if !local(&window) {
        return agent::Pick::Unavailable;
    }
    #[cfg(windows)]
    let Ok(hwnd) = window.hwnd().map(|handle| handle.0 as isize) else {
        return agent::Pick::Unavailable;
    };
    #[cfg(not(windows))]
    let hwnd = 0;
    tauri::async_runtime::spawn_blocking(move || agent::pick(hwnd))
        .await
        .unwrap_or(agent::Pick::Unavailable)
}

#[tauri::command]
async fn agent_prompt(window: tauri::WebviewWindow, project: u32, text: String) -> agent::Reply {
    if !local(&window) {
        return agent::Reply::Unavailable;
    }
    tauri::async_runtime::spawn_blocking(move || agent::prompt(project, &text))
        .await
        .unwrap_or(agent::Reply::Unknown)
}

#[tauri::command]
async fn host_status(window: tauri::WebviewWindow) -> host::Status {
    if !local(&window) {
        return host::Status::Offline;
    }
    tauri::async_runtime::spawn_blocking(host::probe)
        .await
        .unwrap_or(host::Status::Offline)
}

#[tauri::command]
async fn model_config_get(window: tauri::WebviewWindow) -> model::ModelConfigView {
    if !local(&window) {
        return model::ModelConfigView::Unavailable { reason: model::UnavailableReason::Io };
    }
    tauri::async_runtime::spawn_blocking(model::get)
        .await
        .unwrap_or(model::ModelConfigView::Unavailable { reason: model::UnavailableReason::Io })
}

#[tauri::command]
async fn model_config_save(window: tauri::WebviewWindow, request: model::SaveRequest) -> model::ModelConfigSaveResult {
    if !local(&window) {
        return model::ModelConfigSaveResult::Failed { reason: model::SaveFailureReason::Io };
    }
    tauri::async_runtime::spawn_blocking(move || agent::with_settings(
        model::ModelConfigSaveResult::Failed { reason: model::SaveFailureReason::Io },
        || model::save(request),
    ))
        .await
        .unwrap_or(model::ModelConfigSaveResult::Failed { reason: model::SaveFailureReason::Io })
}

#[tauri::command]
async fn model_config_test(window: tauri::WebviewWindow) -> model::ModelConfigTestResult {
    if !local(&window) {
        return model::ModelConfigTestResult::Unavailable;
    }
    tauri::async_runtime::spawn_blocking(move || agent::with_settings(
        model::ModelConfigTestResult::Unavailable,
        model::test_connection,
    ))
        .await
        .unwrap_or(model::ModelConfigTestResult::Unknown)
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PlatformIdentity {
    product: &'static str,
    version: &'static str,
    shell: &'static str,
    host: &'static str,
}

#[tauri::command]
fn platform_identity() -> PlatformIdentity {
    PlatformIdentity {
        product: "Embit",
        version: env!("CARGO_PKG_VERSION"),
        shell: "tauri",
        host: "unchecked",
    }
}

fn desktop_context() -> tauri::Context<tauri::Wry> {
    let mut context = tauri::generate_context!();
    // tauri-build reads the source directory in tauri.conf.json. F13 ships
    // the pinned runtime beside the executable, independent of the cwd.
    let mode = &mut context.config_mut().bundle.windows.webview_install_mode;
    if let tauri::utils::config::WebviewInstallMode::FixedRuntime { path } = mode {
        *path = "webview2-fixed".into();
    }
    context
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .invoke_handler(tauri::generate_handler![
            platform_identity,
            host_status,
            project_pick,
            agent_prompt,
            model_config_get,
            model_config_save,
            model_config_test
        ])
        .run(desktop_context())
        .expect("error while running the Embit desktop shell");
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fixed_runtime_is_inside_the_product_directory() {
        let context = desktop_context();
        assert!(matches!(
            &context.config().bundle.windows.webview_install_mode,
            tauri::utils::config::WebviewInstallMode::FixedRuntime { path }
                if path == std::path::Path::new("webview2-fixed")
        ));
    }

    #[test]
    fn identity_alone_cannot_authenticate_a_host() {
        let identity = platform_identity();
        assert_eq!(identity.product, "Embit");
        assert_eq!(identity.version, env!("CARGO_PKG_VERSION"));
        assert_eq!(identity.shell, "tauri");
        assert_eq!(identity.host, "unchecked");
    }
}
