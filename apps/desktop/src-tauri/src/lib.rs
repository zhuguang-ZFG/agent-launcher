use serde::Serialize;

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
        host: "not-connected",
    }
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .invoke_handler(tauri::generate_handler![platform_identity])
        .run(tauri::generate_context!())
        .expect("error while running the Embit desktop shell");
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn identity_reports_tauri_shell_without_host() {
        let identity = platform_identity();
        assert_eq!(identity.product, "Embit");
        assert_eq!(identity.version, env!("CARGO_PKG_VERSION"));
        assert_eq!(identity.shell, "tauri");
        assert_eq!(identity.host, "not-connected");
    }
}
