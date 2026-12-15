use crate::{picker, runner};
use serde::{Deserialize, Serialize};
use std::{
    env, fs,
    io::Read,
    path::{Path, PathBuf},
    sync::Mutex,
};
use uuid::Uuid;

#[derive(Serialize, Debug, PartialEq)]
#[serde(tag = "state", rename_all = "kebab-case")]
pub enum Pick {
    Selected {
        project: u32,
        path: String,
        model: Option<String>,
    },
    Cancelled,
    Unavailable,
    Managed,
    Busy,
}

#[derive(Serialize, Debug, PartialEq)]
#[serde(tag = "state", rename_all = "kebab-case")]
pub enum Reply {
    Answered { text: String },
    Unavailable,
    Managed,
    Busy,
    Stale,
    Failed,
    Unknown,
    TooLong,
}

#[derive(Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
struct Model {
    default_provider: String,
    default_model: String,
}

impl Model {
    fn load(dir: &Path) -> Option<Self> {
        let mut data = String::new();
        fs::File::open(dir.join("settings.json"))
            .ok()?
            .take(262145)
            .read_to_string(&mut data)
            .ok()?;
        if data.len() > 262144 {
            return None;
        }
        let value: Model = serde_json::from_str(data.trim_start_matches('\u{feff}')).ok()?;
        for id in [&value.default_provider, &value.default_model] {
            if id.is_empty()
                || id.len() > 256
                || id.starts_with('-')
                || id.chars().any(|c| c.is_control() || c.is_whitespace())
            {
                return None;
            }
        }
        Some(value)
    }
}

fn agent_dir() -> Option<PathBuf> {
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

fn managed(dir: &Path) -> bool {
    dir.ancestors().any(|parent| {
        !matches!(fs::symlink_metadata(parent.join(".chipdeck-owner.json")),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound)
    })
}

struct Project {
    id: u32,
    path: PathBuf,
    agent: PathBuf,
    model: Option<Model>,
    session: String,
    uncertain: bool,
}

// Both selection and inference take this lock without waiting. Only a native
// folder picker can establish a working directory; WebView receives no session ID.
static ACTIVE: Mutex<Option<Project>> = Mutex::new(None);

pub fn pick(hwnd: isize) -> Pick {
    let Ok(mut active) = ACTIVE.try_lock() else {
        return Pick::Busy;
    };
    let path = match picker::choose(hwnd) {
        Ok(Some(path)) => path,
        Ok(None) => return Pick::Cancelled,
        Err(_) => return Pick::Unavailable,
    };
    let Some(dir) = agent_dir() else {
        return Pick::Unavailable;
    };
    select(&mut active, &path, dir)
}

fn select(active: &mut Option<Project>, selected: &Path, agent: PathBuf) -> Pick {
    let Ok(path) = fs::canonicalize(selected) else {
        return Pick::Unavailable;
    };
    if !path.is_dir() || !selected.is_absolute() {
        return Pick::Unavailable;
    }
    if managed(selected) || managed(&path) {
        return Pick::Managed;
    }
    let Some(display) = path.to_str() else {
        return Pick::Unavailable;
    };
    let display = display
        .strip_prefix(r"\\?\UNC\")
        .map(|unc| format!(r"\\{unc}"))
        .unwrap_or_else(|| display.strip_prefix(r"\\?\").unwrap_or(display).to_owned());
    let model = Model::load(&agent);
    let label = model
        .as_ref()
        .map(|m| format!("{}/{}", m.default_provider, m.default_model));
    if let Some(previous) = active.as_ref() {
        if previous.path == path
            && previous.agent == agent
            && previous.model == model
            && !previous.uncertain
        {
            return Pick::Selected {
                project: previous.id,
                path: display,
                model: label,
            };
        }
    }
    let Some(id) = active.as_ref().map_or(0, |p| p.id).checked_add(1) else {
        return Pick::Unavailable;
    };
    *active = Some(Project {
        id,
        path,
        agent,
        model,
        session: Uuid::new_v4().to_string(),
        uncertain: false,
    });
    Pick::Selected {
        project: id,
        path: display,
        model: label,
    }
}

pub fn prompt(id: u32, text: &str) -> Reply {
    let Ok(mut active) = ACTIVE.try_lock() else {
        return Reply::Busy;
    };
    let Some(project) = active.as_mut() else {
        return Reply::Stale;
    };
    let Ok(exe) = env::current_exe().and_then(fs::canonicalize) else {
        return Reply::Unavailable;
    };
    project.send(id, text, |project, model| {
        runner::run(
            exe.parent().ok_or(runner::RunError::Unavailable)?,
            &project.path,
            &project.agent,
            &project.session,
            &model.default_provider,
            &model.default_model,
            text,
        )
    })
}

impl Project {
    fn send(
        &mut self,
        id: u32,
        text: &str,
        run: impl FnOnce(&Self, &Model) -> Result<String, runner::RunError>,
    ) -> Reply {
        if id != self.id
            || self.uncertain
            || !self.path.is_dir()
            || fs::canonicalize(&self.path).ok().as_ref() != Some(&self.path)
        {
            return Reply::Stale;
        }
        if text.len() > 12000 {
            return Reply::TooLong;
        }
        if text.trim().is_empty() {
            return Reply::Failed;
        }
        if managed(&self.path) {
            return Reply::Managed;
        }
        let Some(model) = &self.model else {
            return Reply::Unavailable;
        };
        if Model::load(&self.agent).as_ref() != Some(model) {
            return Reply::Stale;
        }
        match run(self, model) {
            Ok(text) if !text.trim().is_empty() && text.len() <= 262144 => Reply::Answered { text },
            Err(runner::RunError::Unavailable) => Reply::Unavailable,
            Err(runner::RunError::Failed) => Reply::Failed,
            _ => {
                self.uncertain = true;
                Reply::Unknown
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn project_and_session_stay_bound_until_the_user_switches() {
        let dir = env::temp_dir().join(Uuid::new_v4().to_string());
        let a = dir.join("a");
        let b = dir.join("b");
        fs::create_dir_all(&a).unwrap();
        fs::create_dir_all(&b).unwrap();
        let mut current = None;
        assert!(matches!(
            select(&mut current, &a, dir.clone()),
            Pick::Selected { model: None, .. }
        ));
        assert_eq!(
            current.as_mut().unwrap().send(1, "hi", |_, _| panic!()),
            Reply::Unavailable
        );
        let settings = dir.join("settings.json");
        fs::write(
            &settings,
            r#"{"defaultModel":"test","defaultProvider":"local"}"#,
        )
        .unwrap();
        let selected = select(&mut current, &a, dir.clone());
        let session = current.as_ref().unwrap().session.clone();
        assert_eq!(select(&mut current, &a, dir.clone()), selected);
        for text in ["first", "second"] {
            let reply = current.as_mut().unwrap().send(2, text, |p, _| {
                assert_eq!(p.session, session);
                assert_eq!(p.path, a.canonicalize().unwrap());
                Ok(text.into())
            });
            assert_eq!(reply, Reply::Answered { text: text.into() });
        }
        select(&mut current, &b, dir.clone());
        let p = current.as_mut().unwrap();
        assert_ne!(p.session, session);
        assert_eq!(p.send(2, "late", |_, _| panic!()), Reply::Stale);
        assert_eq!(
            p.send(3, "lost", |_, _| Err(runner::RunError::Unknown)),
            Reply::Unknown
        );
        assert_eq!(p.send(3, "lost", |_, _| panic!()), Reply::Stale);
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn owner_and_model_changes_block_dispatch() {
        let dir = env::temp_dir().join(Uuid::new_v4().to_string());
        let root = dir.join("project");
        fs::create_dir_all(&root).unwrap();
        let settings = dir.join("settings.json");
        fs::write(
            &settings,
            r#"{"defaultModel":"model","defaultProvider":"local"}"#,
        )
        .unwrap();
        let mut active = None;
        select(&mut active, &root, dir.clone());
        let p = active.as_mut().unwrap();
        assert_eq!(
            p.send(1, &"测".repeat(4001), |_, _| panic!()),
            Reply::TooLong
        );
        fs::write(settings, "{}").unwrap();
        assert_eq!(p.send(1, "hi", |_, _| panic!()), Reply::Stale);
        fs::write(dir.join(".chipdeck-owner.json"), "{}").unwrap();
        assert_eq!(p.send(1, "hi", |_, _| panic!()), Reply::Managed);
        assert_eq!(select(&mut active, &root, dir.clone()), Pick::Managed);
        fs::remove_dir_all(dir).unwrap();
    }
}
