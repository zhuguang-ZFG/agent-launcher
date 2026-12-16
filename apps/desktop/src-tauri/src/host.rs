use serde::{Deserialize, Serialize};
use std::{
    collections::HashSet,
    env, fs,
    io::Read,
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::{mpsc, Mutex},
    thread,
    time::{Duration, Instant},
};

const OWNER: &str = ".chipdeck-owner.json";
const OUTPUT_LIMIT: usize = 1024 * 1024;
static PROBE: Mutex<()> = Mutex::new(());

#[derive(Debug, PartialEq, Serialize)]
#[serde(tag = "state", rename_all = "kebab-case")]
pub enum Status {
    NoRuntime,
    NoOwner,
    Offline,
    IdentityMismatch,
    Authenticated {
        sessions: usize,
        phases: PhaseCounts,
    },
}

#[derive(Debug, Default, PartialEq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub struct PhaseCounts {
    starting: usize,
    idle: usize,
    running: usize,
    awaiting_approval: usize,
    cancelling: usize,
    interrupted: usize,
    faulted: usize,
    closed: usize,
}

pub fn trusted_page(url: &tauri::Url) -> bool {
    matches!(
        url.as_str(),
        "http://tauri.localhost/"
            | "http://tauri.localhost/index.html"
            | "tauri://localhost/"
            | "tauri://localhost/index.html"
    )
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Success {
    result: SessionList,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct SessionList {
    sessions: Vec<Session>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct Session {
    session_id: String,
    phase: String,
}

impl Session {
    fn valid_id(&self) -> bool {
        self.session_id.len() == 36
            && self.session_id.bytes().enumerate().all(|(i, b)| {
                if matches!(i, 8 | 13 | 18 | 23) {
                    b == b'-'
                } else {
                    matches!(b, b'0'..=b'9' | b'a'..=b'f')
                }
            })
    }
}

impl SessionList {
    fn status(self) -> Status {
        let sessions = self.sessions.len();
        let mut ids = HashSet::with_capacity(sessions);
        let mut phases = PhaseCounts::default();
        for session in self.sessions {
            if !session.valid_id() || !ids.insert(session.session_id) {
                return Status::Offline;
            }
            match session.phase.as_str() {
                "starting" => phases.starting += 1,
                "idle" => phases.idle += 1,
                "running" => phases.running += 1,
                "awaiting-approval" => phases.awaiting_approval += 1,
                "cancelling" => phases.cancelling += 1,
                "interrupted" => phases.interrupted += 1,
                "faulted" => phases.faulted += 1,
                "closed" => phases.closed += 1,
                _ => return Status::Offline,
            }
        }
        Status::Authenticated { sessions, phases }
    }
}

fn receipt(exit: Option<i32>, bytes: &[u8]) -> Status {
    if bytes.len() > OUTPUT_LIMIT {
        return Status::Offline;
    }
    if exit == Some(0) {
        if let Ok(success) = serde_json::from_slice::<Success>(bytes) {
            return success.result.status();
        }
    } else if exit == Some(1)
        && serde_json::from_slice::<serde_json::Value>(bytes).ok()
            == Some(
                serde_json::json!({"error":"OwnerIdentityMismatch", "hostMayHaveMutated":false}),
            )
    {
        return Status::IdentityMismatch;
    }
    Status::Offline
}

// The packaged native client checks the peer process, user and owner epoch on
// every call. Never trust an owner file alone or pass session IDs to WebView.
fn query(client: &Path, owner: &Path) -> Option<(i32, Vec<u8>)> {
    let mut command = Command::new(client);
    command
        .args(["session", "list", "--owner"])
        .arg(owner)
        .current_dir(client.parent().unwrap())
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x08000000); // CREATE_NO_WINDOW
    }
    let mut child = command.spawn().ok()?;
    let until = Instant::now() + Duration::from_secs(8);
    let stdout = child.stdout.take().unwrap();
    let (tx, rx) = mpsc::channel();
    thread::spawn(move || {
        let mut output = Vec::new();
        if stdout
            .take(OUTPUT_LIMIT as u64 + 1)
            .read_to_end(&mut output)
            .is_ok()
        {
            let _ = tx.send(output);
        }
    });
    if let Ok(output) = rx.recv_timeout(until.saturating_duration_since(Instant::now())) {
        while output.len() <= OUTPUT_LIMIT && Instant::now() < until {
            match child.try_wait() {
                Ok(Some(exit)) => return Some((exit.code()?, output)),
                Ok(None) => thread::sleep(Duration::from_millis(10)),
                Err(_) => break,
            }
        }
    }
    let _ = child.kill();
    let _ = child.wait();
    None
}

fn owner_path(cwd: &Path, args: &[std::ffi::OsString]) -> Option<PathBuf> {
    match args {
        [flag, root] if flag == "--root" && Path::new(root).is_absolute() => Some(Path::new(root).join(OWNER)),
        [] => cwd.ancestors().map(|p| p.join(OWNER)).find(|path| {
            !matches!(fs::symlink_metadata(path), Err(e) if e.kind() == std::io::ErrorKind::NotFound)
        }),
        _ => None,
    }
}

pub fn probe() -> Status {
    let Ok(_guard) = PROBE.try_lock() else {
        return Status::Offline;
    };
    let Ok(exe) = env::current_exe().and_then(fs::canonicalize) else {
        return Status::NoRuntime;
    };
    let Some(package) = exe.parent() else {
        return Status::NoRuntime;
    };
    let client = package.join("runtime").join("AgentLauncher.Host.exe");
    if !client.is_file() || fs::canonicalize(&client).ok().as_ref() != Some(&client) {
        return Status::NoRuntime;
    }
    let Ok(cwd) = env::current_dir() else {
        return Status::NoOwner;
    };
    let Some(owner) = owner_path(&cwd, &env::args_os().skip(1).collect::<Vec<_>>()) else {
        return Status::NoOwner;
    };
    if !fs::symlink_metadata(&owner).is_ok_and(|m| m.is_file() && m.len() <= OUTPUT_LIMIT as u64) {
        return Status::NoOwner;
    }
    query(&client, &owner).map_or(Status::Offline, |(code, bytes)| receipt(Some(code), &bytes))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[ignore = "requires a local packaged Host executable in EMBIT_TEST_HOST_CLIENT"]
    fn real_host_refuses_absent_owner_without_creating_one() {
        let client = PathBuf::from(env::var_os("EMBIT_TEST_HOST_CLIENT").unwrap());
        let owner = env::temp_dir()
            .join(format!("embit-absent-{}", std::process::id()))
            .join(OWNER);
        assert!(!owner.exists());
        let (code, bytes) = query(&client, &owner).expect("native session list completed");
        assert_eq!(code, 1);
        let body: serde_json::Value = serde_json::from_slice(&bytes).unwrap();
        assert_eq!(
            body,
            serde_json::json!({"error":"HostAuthorityUnavailable","hostMayHaveMutated":false})
        );
        assert_eq!(receipt(Some(code), &bytes), Status::Offline);
        assert!(!owner.exists());
    }

    #[test]
    fn authenticated_exposes_only_totals_and_all_eight_phase_counts() {
        let mut expected = serde_json::json!({
            "state": "authenticated", "sessions": 0,
            "phases": {
                "starting": 0, "idle": 0, "running": 0, "awaiting-approval": 0,
                "cancelling": 0, "interrupted": 0, "faulted": 0, "closed": 0
            }
        });
        let mut sessions = Vec::new();
        let mut check = |phase: Option<&str>| {
            if let Some(name) = phase {
                sessions.push(serde_json::json!({
                    "sessionId": format!("602cd2d2-a05d-4672-8397-{:012x}", sessions.len()),
                    "phase": name
                }));
                expected["sessions"] = sessions.len().into();
                let count = &mut expected["phases"][name];
                *count = (count.as_u64().unwrap() + 1).into();
            }
            let bytes =
                serde_json::to_vec(&serde_json::json!({"result": {"sessions": sessions}})).unwrap();
            assert_eq!(
                serde_json::to_value(receipt(Some(0), &bytes)).unwrap(),
                expected
            );
        };
        check(None);
        for name in [
            "starting",
            "idle",
            "running",
            "awaiting-approval",
            "cancelling",
            "interrupted",
            "faulted",
            "closed",
            "running",
        ] {
            check(Some(name));
        }
    }

    #[test]
    fn duplicate_or_noncanonical_session_and_unknown_phase_reject_the_whole_list() {
        let id = "602cd2d2-a05d-4672-8397-c9fb70a38d0d";
        let first = serde_json::json!({"sessionId": id, "phase": "idle"});
        for second in [
            first.clone(),
            serde_json::json!({"sessionId": id, "phase": "closed"}),
            serde_json::json!({"sessionId": id.to_ascii_uppercase(), "phase": "running"}),
            serde_json::json!({"sessionId": "602CD2D2-a05d-4672-8397-c9fb70a38d0e", "phase": "idle"}),
            serde_json::json!({"sessionId": "602cd2d2-a05d-4672-8397-c9fb70a38d0e", "phase": "unknown"}),
        ] {
            let bytes = serde_json::to_vec(&serde_json::json!({
                "result": {"sessions": [first, second]}
            }))
            .unwrap();
            assert_eq!(receipt(Some(0), &bytes), Status::Offline);
        }
    }

    #[test]
    fn authenticated_requires_success_and_complete_session_receipt() {
        let valid = br#"{"result":{"sessions":[{"phase":"idle","sessionId":"602cd2d2-a05d-4672-8397-c9fb70a38d0d"}]}}"#;
        assert_eq!(
            receipt(Some(0), valid),
            Status::Authenticated {
                sessions: 1,
                phases: PhaseCounts {
                    idle: 1,
                    ..PhaseCounts::default()
                },
            }
        );
        assert_eq!(receipt(Some(1), valid), Status::Offline);
        assert_eq!(
            receipt(Some(0), br#"{"result":{"sessions":[]},"error":"refused"}"#),
            Status::Offline
        );
        assert_eq!(
            receipt(
                Some(0),
                br#"{"result":{"sessions":[{"phase":"idle","sessionId":"broken"}]}}"#
            ),
            Status::Offline
        );
        assert_eq!(
            receipt(
                Some(1),
                br#"{"error":"OwnerIdentityMismatch","hostMayHaveMutated":false}"#
            ),
            Status::IdentityMismatch
        );
        assert_eq!(receipt(Some(0), &[b' '; 1024]), Status::Offline);
    }

    #[test]
    fn only_local_main_page_and_explicit_absolute_root() {
        assert!(trusted_page(&"http://tauri.localhost/".parse().unwrap()));
        assert!(!trusted_page(
            &"http://tauri.localhost:8123/".parse().unwrap()
        ));
        assert!(!trusted_page(&"https://example.org/".parse().unwrap()));
        let cwd = env::current_dir().unwrap();
        assert_eq!(
            owner_path(&cwd, &["--root".into(), cwd.clone().into()]),
            Some(cwd.join(OWNER))
        );
        assert!(owner_path(&cwd, &["--root".into(), "relative".into()]).is_none());
    }
}
