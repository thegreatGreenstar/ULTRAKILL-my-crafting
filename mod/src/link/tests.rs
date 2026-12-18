// SPDX-License-Identifier: MIT
//! Link tests against the independent fake ULTRAKILL plugin. Each test owns a
//! temporary runtime directory, so no real Horizon session is touched.

use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Mutex, Once, OnceLock};
use std::time::{Duration, Instant};

use ukmc_protocol::Rendezvous;
use ukmc_protocol::message::{Message, World};

use super::{FRAME_HEIGHT, FRAME_WIDTH, Link, LinkConfig, LinkStatus};

static NEXT_DIR: AtomicU32 = AtomicU32::new(0);
static LOG_INIT: Once = Once::new();
static LOGS: OnceLock<Mutex<Vec<String>>> = OnceLock::new();

struct Capture;

impl log::Log for Capture {
    fn enabled(&self, _: &log::Metadata<'_>) -> bool {
        true
    }

    fn log(&self, record: &log::Record<'_>) {
        if let Some(logs) = LOGS.get() {
            logs.lock().unwrap().push(format!(
                "{} {}: {}",
                record.level(),
                record.target(),
                record.args()
            ));
        }
    }

    fn flush(&self) {}
}

fn capture_logs() -> &'static Mutex<Vec<String>> {
    LOG_INIT.call_once(|| {
        LOGS.get_or_init(|| Mutex::new(Vec::new()));
        let _ = log::set_logger(&Capture);
        log::set_max_level(log::LevelFilter::Trace);
    });
    LOGS.get().unwrap()
}

fn runtime_dir(label: &str) -> PathBuf {
    let dir = PathBuf::from(format!(
        "/tmp/opencode/ukmc-link-test-{}-{}-{label}",
        std::process::id(),
        NEXT_DIR.fetch_add(1, Ordering::SeqCst)
    ));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    std::fs::set_permissions(&dir, std::os::unix::fs::PermissionsExt::from_mode(0o700)).unwrap();
    dir
}

fn fake_peer_path() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("../tools/fake_peers/fake_ultrakill.py")
}

fn wait_for_rendezvous(dir: &Path, timeout: Duration) -> Rendezvous {
    let start = Instant::now();
    let path = dir.join("rendezvous.json");
    while start.elapsed() < timeout {
        if let Ok(bytes) = std::fs::read(&path)
            && let Ok(file) = Rendezvous::decode(&bytes)
        {
            return file;
        }
        std::thread::sleep(Duration::from_millis(10));
    }
    panic!("no rendezvous file in {}", dir.display());
}

fn spawn_fake(dir: &Path, transport: &str, extra: &[&str]) -> Child {
    Command::new("python3")
        .arg(fake_peer_path())
        .arg("--runtime-dir")
        .arg(dir)
        .arg("--transport")
        .arg(transport)
        .args(extra)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .expect("python3 and the fake peer are available")
}

fn finish(mut child: Child, timeout: Duration) -> (String, String) {
    let start = Instant::now();
    loop {
        if child.try_wait().unwrap().is_some() {
            break;
        }
        if start.elapsed() > timeout {
            let _ = child.kill();
            break;
        }
        std::thread::sleep(Duration::from_millis(20));
    }
    let mut stdout = String::new();
    let mut stderr = String::new();
    if let Some(mut out) = child.stdout.take() {
        let _ = out.read_to_string(&mut stdout);
    }
    if let Some(mut err) = child.stderr.take() {
        let _ = err.read_to_string(&mut stderr);
    }
    (stdout, stderr)
}

/// The fake peer's deterministic scene colour plane.
fn expected_rgba(width: u32, height: u32, id: u64) -> Vec<u8> {
    let mut out = Vec::with_capacity(width as usize * height as usize * 4);
    for y in 0..height {
        for x in 0..width {
            out.push(((x * 7) as u64 + id * 13) as u8);
            out.push(((y * 11) as u64 + id * 3) as u8);
            out.push((((x + y) * 5) as u64 + id) as u8);
            out.push(255);
        }
    }
    out
}

fn run_transport(transport: &str) {
    let logs = capture_logs();
    logs.lock().unwrap().clear();
    let dir = runtime_dir(transport);
    let link = Link::new();
    link.start(LinkConfig {
        runtime_dir: Some(dir.clone()),
    });
    let rendezvous = wait_for_rendezvous(&dir, Duration::from_secs(5));
    link.outbox().send(Message::World(World {
        id: 1,
        dimension: "minecraft:overworld".into(),
        min_y: -64,
        max_y: 320,
        at: [0.0, 64.0, 0.0],
    }));
    let child = spawn_fake(&dir, transport, &["--frames", "5"]);
    let shared = link.shared();
    let mut frames = Vec::new();
    let mut seen_state = None;
    let mut seen_hud = None;
    let start = Instant::now();
    while start.elapsed() < Duration::from_secs(30) {
        if let Some(frame) = shared.take_frame() {
            frames.push(frame);
        }
        let current = shared.snapshot();
        if seen_state.is_none() {
            seen_state = current.state.clone();
        }
        if seen_hud.is_none() {
            seen_hud = current.hud.clone();
        }
        if shared.status() == LinkStatus::Stopped {
            break;
        }
        if frames.last().is_some_and(|frame| frame.id >= 5) {
            break;
        }
        std::thread::sleep(Duration::from_millis(5));
    }
    let (stdout, stderr) = finish(child, Duration::from_secs(20));
    // Drain whatever the mailbox still holds after the peer exited.
    while let Some(frame) = shared.take_frame() {
        frames.push(frame);
    }
    link.stop();
    let lifecycle = std::fs::read_to_string(dir.join("lifecycle.log")).unwrap_or_default();
    let _ = std::fs::remove_dir_all(&dir);

    assert!(
        stdout.contains("\"status\": \"PASS\"") || stdout.contains("\"status\":\"PASS\""),
        "fake peer did not pass over {transport}: {stdout}\n{stderr}"
    );
    assert!(!frames.is_empty(), "no frame arrived over {transport}");
    let mut last = 0;
    for frame in &frames {
        assert!(
            frame.id > last,
            "frame ids went backwards: {last} then {}",
            frame.id
        );
        last = frame.id;
        assert_eq!((frame.width, frame.height), (FRAME_WIDTH, FRAME_HEIGHT));
        assert_eq!(
            frame.rgba,
            expected_rgba(frame.width, frame.height, frame.id),
            "frame {} pixels differ from the fake peer's pattern",
            frame.id
        );
    }
    assert_eq!(last, 5, "the newest frame did not arrive over {transport}");
    assert!(shared.frame_count() >= 1);
    // The plugin's live state and HUD reach the snapshot the HUD draws from.
    let state = seen_state
        .clone()
        .unwrap_or_else(|| panic!("no state snapshot: {seen_state:?}"));
    assert_eq!(state.world_id, 1);
    assert_eq!(state.mode, ukmc_protocol::message::WorldMode::V1);
    let hud = seen_hud
        .clone()
        .unwrap_or_else(|| panic!("no HUD snapshot: {seen_hud:?}"));
    assert_eq!(hud.health, 100.0);
    assert_eq!(hud.max_health, 100.0);
    assert_eq!(hud.style.rank, "D");
    assert_eq!(hud.weapon.name, "Revolver");
    assert_eq!(hud.weapon.ammo, 6);
    let token = rendezvous.token;
    assert!(
        lifecycle.contains("start mod="),
        "no start line: {lifecycle}"
    );
    assert!(
        lifecycle.contains("ready protocol=1"),
        "no ready line: {lifecycle}"
    );
    assert!(lifecycle.contains("stop"), "no stop line: {lifecycle}");
    assert!(
        !lifecycle.contains(&token),
        "the lifecycle log holds the token"
    );
    assert!(
        !stdout.contains(&token) && !stderr.contains(&token),
        "the fake peer logged the token"
    );
    for line in logs.lock().unwrap().iter() {
        assert!(!line.contains(&token), "the mod logged the token: {line}");
    }
}

#[test]
fn shm_frames_are_taken_and_verified() {
    run_transport("shm");
}

#[test]
fn tcp_frames_are_taken_and_verified() {
    run_transport("tcp");
}

#[test]
fn a_disjoint_version_range_is_refused_clearly() {
    let dir = runtime_dir("version");
    let link = Link::new();
    link.start(LinkConfig {
        runtime_dir: Some(dir.clone()),
    });
    let _ = wait_for_rendezvous(&dir, Duration::from_secs(5));
    let child = spawn_fake(
        &dir,
        "shm",
        &[
            "--frames",
            "0",
            "--protocol-min",
            "3",
            "--protocol-max",
            "4",
            "--expect-error",
            "unsupported_version",
        ],
    );
    let (stdout, stderr) = finish(child, Duration::from_secs(20));
    let start = Instant::now();
    while start.elapsed() < Duration::from_secs(5)
        && link
            .shared()
            .snapshot()
            .last_error
            .as_deref()
            .is_none_or(|error| !error.contains("no common version"))
    {
        std::thread::sleep(Duration::from_millis(10));
    }
    let snapshot = link.shared().snapshot();
    link.stop();
    let _ = std::fs::remove_dir_all(&dir);
    assert!(
        stdout.contains("\"status\": \"PASS\"") || stdout.contains("\"status\":\"PASS\""),
        "fake peer did not pass: {stdout}\n{stderr}"
    );
    assert!(
        snapshot
            .last_error
            .as_deref()
            .is_some_and(|error| error.contains("no common version")),
        "mod error was {:?}",
        snapshot.last_error
    );
}

#[test]
fn start_stop_restart_is_clean() {
    let dir = runtime_dir("restart");
    let link = Link::new();
    link.start(LinkConfig {
        runtime_dir: Some(dir.clone()),
    });
    let _ = wait_for_rendezvous(&dir, Duration::from_secs(5));
    assert!(dir.join("rendezvous.json").exists());
    link.stop();
    assert_eq!(link.shared().status(), LinkStatus::Stopped);
    assert!(!dir.join("rendezvous.json").exists());
    link.start(LinkConfig {
        runtime_dir: Some(dir.clone()),
    });
    let _ = wait_for_rendezvous(&dir, Duration::from_secs(5));
    link.stop();
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn check_ready_accepts_proton_zero_dev_when_ino_and_size_match() {
    use super::check_ready;
    use ukmc_protocol::ErrorCode;
    use ukmc_protocol::message::{Mapping, Ready, Transport};

    let session = "0123456789abcdef0123456789abcdef";
    let ok_proton = Ready {
        session: session.into(),
        transport: Transport::Shm,
        mapping: Some(Mapping {
            dev: "0".into(),
            ino: "432030".into(),
            size: 7078400,
        }),
    };
    assert!(check_ready(&ok_proton, session, Transport::Shm, 28, 432030, 7078400).is_ok());

    let bad_ino = Ready {
        session: session.into(),
        transport: Transport::Shm,
        mapping: Some(Mapping {
            dev: "0".into(),
            ino: "999999".into(),
            size: 7078400,
        }),
    };
    assert_eq!(
        check_ready(&bad_ino, session, Transport::Shm, 28, 432030, 7078400)
            .unwrap_err()
            .code,
        ErrorCode::MappingMismatch
    );

    let bad_dev = Ready {
        session: session.into(),
        transport: Transport::Shm,
        mapping: Some(Mapping {
            dev: "99".into(),
            ino: "432030".into(),
            size: 7078400,
        }),
    };
    assert_eq!(
        check_ready(&bad_dev, session, Transport::Shm, 28, 432030, 7078400)
            .unwrap_err()
            .code,
        ErrorCode::MappingMismatch
    );
}

#[test]
fn effects_keep_the_newest_sequence_of_the_current_world() {
    use crate::link::Shared;
    use ukmc_protocol::message::{Effect, EffectKind, Effects};

    fn nail(id: u32) -> Effect {
        Effect {
            id,
            kind: EffectKind::Nail,
            x: 1.0,
            y: 2.0,
            z: 3.0,
            rx: 0.0,
            ry: 0.0,
            rz: 0.0,
            rw: 1.0,
            vx: 0.0,
            vy: 0.0,
            vz: 0.0,
            scale: 1.0,
            ttl_ms: 0,
            stuck: true,
        }
    }

    let shared = Shared::new();
    shared.set_world(7);
    shared.accept_effects(Effects {
        seq: 2,
        world_id: 7,
        items: vec![nail(1)],
    });
    // An older sequence is dropped.
    shared.accept_effects(Effects {
        seq: 1,
        world_id: 7,
        items: vec![nail(2)],
    });
    // Another world's effects are dropped.
    shared.accept_effects(Effects {
        seq: 3,
        world_id: 8,
        items: vec![nail(3)],
    });
    let snapshot = shared.snapshot();
    let effects = snapshot.effects.expect("effects kept");
    assert_eq!(effects.seq, 2);
    assert_eq!(effects.items[0].id, 1);
}
