use serde::Serialize;

mod host;

#[tauri::command]
async fn host_status(window: tauri::WebviewWindow) -> host::Status {
    let Ok(url) = window.url() else {
        return host::Status::Offline;
    };
    if window.label() != "main" || !host::trusted_page(&url) {
        return host::Status::Offline;
    }
    tauri::async_runtime::spawn_blocking(host::probe)
        .await
        .unwrap_or(host::Status::Offline)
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
        .invoke_handler(tauri::generate_handler![platform_identity, host_status])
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
