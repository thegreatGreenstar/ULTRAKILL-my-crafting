// SPDX-License-Identifier: MIT
//! The link lifecycle: a worker thread owns the version 1 control server, the
//! game thread only queues outbound messages and reads snapshots. Hook methods
//! take `&self` and run on the render and game threads, so every shared part is
//! behind a lock or an atomic and no hook ever waits on the socket.

use std::collections::VecDeque;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::os::fd::AsRawFd;
use std::os::unix::fs::{MetadataExt, OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use ukmc_protocol::message::{
    Bye, Effects, Error as ErrorMessage, Focus, FrameDescriptor, Hello, Hud, Message, Ping, Pong,
    Ready, ReadyAck, State, Switch, SwitchAck, Transport, Welcome, WorldMode,
};
use ukmc_protocol::record::{RecordContext, RecordHeader, RecordKind};
use ukmc_protocol::{
    ErrorCode, PROTOCOL_MIN, PROTOCOL_VERSION, ProtocolError, Rendezvous, VersionRange,
    decode_effects, decode_message, encode_message, encode_record,
};

use crate::frame::{Frame, SegmentMap};

/// The log target for every mod line.
pub const TARGET: &str = "ultrakill";
pub const HEARTBEAT_MS: u16 = 500;
pub const TIMEOUT_MS: u16 = 5000;
/// Picture size: 16:9 with a 1024-pixel longest side, inside Horizon's limits.
pub const FRAME_WIDTH: u32 = 1024;
pub const FRAME_HEIGHT: u32 = 576;
pub const MAX_PLANES: u8 = 1;
const MOD_VERSION: &str = "ukmc_horizon 0.1.0";

/// The bytes one slot needs for a 1024x576 RGBA picture plus its header.
pub fn slot_stride() -> u32 {
    let needed = 128u64 + u64::from(FRAME_WIDTH) * u64::from(FRAME_HEIGHT) * 4;
    (needed.div_ceil(64) * 64) as u32
}

fn frame_limits() -> ukmc_protocol::frame::FrameLimits {
    ukmc_protocol::frame::FrameLimits {
        width_max: FRAME_WIDTH as u16,
        height_max: FRAME_HEIGHT as u16,
        max_planes: MAX_PLANES,
        slot_stride: slot_stride(),
    }
}

/// What the link is doing, for the HUD and chat.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum LinkStatus {
    Stopped,
    Listening { port: u16 },
    Handshaking,
    Connected { protocol: u16, transport: Transport },
    Failed { detail: String },
}

/// The snapshot the game thread reads from the link worker.
#[derive(Clone, Debug)]
pub struct Snapshot {
    pub status: LinkStatus,
    pub protocol: Option<u16>,
    pub world_id: u32,
    pub state: Option<State>,
    /// When `state` last arrived, so a stopped stream can go stale.
    pub state_at: Option<std::time::Instant>,
    pub hud: Option<Hud>,
    pub effects: Option<Effects>,
    /// When `effects` last arrived, so the renderer can extrapolate.
    pub effects_at: Option<std::time::Instant>,
    pub requested_mode: WorldMode,
    pub acked_mode: WorldMode,
    pub switch_pending: Option<u64>,
    pub switch_error: Option<String>,
    pub ping_rtt_ms: Option<u64>,
    pub last_error: Option<String>,
}

impl Default for Snapshot {
    fn default() -> Self {
        Self {
            status: LinkStatus::Stopped,
            protocol: None,
            world_id: 0,
            state: None,
            state_at: None,
            hud: None,
            effects: None,
            effects_at: None,
            requested_mode: WorldMode::Steve,
            acked_mode: WorldMode::Steve,
            switch_pending: None,
            switch_error: None,
            ping_rtt_ms: None,
            last_error: None,
        }
    }
}

impl Snapshot {
    /// A short link line for the HUD, or `None` when the link is quiet.
    pub fn status_summary(&self) -> Option<String> {
        match &self.status {
            LinkStatus::Stopped => None,
            LinkStatus::Listening { port } => Some(format!("ULTRAKILL link listening on {port}")),
            LinkStatus::Handshaking => Some("ULTRAKILL link handshaking".into()),
            LinkStatus::Connected { .. } => self
                .last_error
                .as_ref()
                .map(|error| format!("ULTRAKILL link: {error}")),
            LinkStatus::Failed { detail } => Some(format!("ULTRAKILL link failed: {detail}")),
        }
    }
}

/// Shared between the worker and every hook.
pub struct Shared {
    inner: Mutex<Snapshot>,
    frame: Mutex<Option<Frame>>,
    frame_count: AtomicU64,
    ping_id: std::sync::atomic::AtomicU32,
    ping_ts: AtomicU64,
    session: AtomicU64,
}

impl Shared {
    fn new() -> Self {
        Self {
            inner: Mutex::new(Snapshot::default()),
            frame: Mutex::new(None),
            frame_count: AtomicU64::new(0),
            ping_id: std::sync::atomic::AtomicU32::new(0),
            ping_ts: AtomicU64::new(0),
            session: AtomicU64::new(0),
        }
    }

    pub fn snapshot(&self) -> Snapshot {
        self.inner.lock().unwrap().clone()
    }

    pub fn status(&self) -> LinkStatus {
        self.inner.lock().unwrap().status.clone()
    }

    /// The newest V1 pose and its arrival instant when connected and younger
    /// than `max_age`, without cloning the full HUD snapshot on every frame.
    pub fn state_if_fresh(&self, max_age: Duration) -> Option<(State, Instant)> {
        let inner = self.inner.lock().unwrap();
        if !matches!(inner.status, LinkStatus::Connected { .. }) {
            return None;
        }
        if inner.acked_mode != WorldMode::V1 {
            return None;
        }
        let at = inner.state_at?;
        if at.elapsed() >= max_age {
            return None;
        }
        let state = inner.state.as_ref()?;
        if state.mode != WorldMode::V1 {
            return None;
        }
        Some((state.clone(), at))
    }

    /// Drop any cached pose when starting a new V1 switch so the puppet waits
    /// for a pose anchored to the player's current Minecraft position.
    pub(crate) fn clear_state(&self) {
        let mut inner = self.inner.lock().unwrap();
        inner.state = None;
        inner.state_at = None;
    }

    /// Counts plugin connections: a new value means a new plugin instance
    /// that may have lost everything the mod sent to the previous one.
    pub fn session(&self) -> u64 {
        self.session.load(Ordering::Acquire)
    }

    #[cfg(test)]
    pub fn frame_count(&self) -> u64 {
        self.frame_count.load(Ordering::Acquire)
    }

    /// Take the newest frame for upload. Only the tick hook calls this.
    pub fn take_frame(&self) -> Option<Frame> {
        self.frame.lock().unwrap().take()
    }

    fn set_frame(&self, frame: Frame) {
        *self.frame.lock().unwrap() = Some(frame);
        self.frame_count.fetch_add(1, Ordering::Release);
    }

    fn set_status(&self, status: LinkStatus) {
        self.inner.lock().unwrap().status = status;
    }

    fn fail(&self, detail: String) {
        let mut inner = self.inner.lock().unwrap();
        inner.last_error = Some(detail.clone());
        inner.status = LinkStatus::Failed { detail };
    }

    fn connected(&self, protocol: u16, transport: Transport) {
        // One more plugin instance reached us. Anything cached for the
        // previous one may no longer exist on its side.
        self.session.fetch_add(1, Ordering::AcqRel);
        let mut inner = self.inner.lock().unwrap();
        inner.protocol = Some(protocol);
        inner.last_error = None;
        inner.switch_pending = None;
        inner.switch_error = None;
        inner.status = LinkStatus::Connected {
            protocol,
            transport,
        };
    }

    fn disconnected(&self) {
        let mut inner = self.inner.lock().unwrap();
        inner.protocol = None;
        inner.switch_pending = None;
        inner.state = None;
        inner.state_at = None;
        inner.hud = None;
        inner.effects = None;
        inner.effects_at = None;
        inner.status = LinkStatus::Listening { port: 0 };
    }

    pub(crate) fn set_world(&self, id: u32) {
        self.inner.lock().unwrap().world_id = id;
    }

    fn accept_state(&self, state: State) {
        let mut inner = self.inner.lock().unwrap();
        if inner.world_id != 0 && state.world_id != inner.world_id {
            return;
        }
        if inner.state.as_ref().is_some_and(|old| state.seq <= old.seq) {
            return;
        }
        inner.state = Some(state);
        inner.state_at = Some(std::time::Instant::now());
    }

    fn accept_hud(&self, hud: Hud) {
        let mut inner = self.inner.lock().unwrap();
        if inner.hud.as_ref().is_some_and(|old| hud.seq <= old.seq) {
            return;
        }
        inner.hud = Some(hud);
    }

    fn accept_effects(&self, effects: Effects) {
        let mut inner = self.inner.lock().unwrap();
        if inner.world_id != 0 && effects.world_id != inner.world_id {
            return;
        }
        if inner
            .effects
            .as_ref()
            .is_some_and(|old| effects.seq <= old.seq)
        {
            return;
        }
        inner.effects = Some(effects);
        inner.effects_at = Some(Instant::now());
    }

    pub(crate) fn set_requested_mode(&self, mode: WorldMode) {
        self.inner.lock().unwrap().requested_mode = mode;
    }

    fn begin_switch(&self, seq: u64) {
        let mut inner = self.inner.lock().unwrap();
        inner.switch_pending = Some(seq);
        inner.switch_error = None;
    }

    fn accept_switch_ack(&self, ack: SwitchAck) {
        let mut inner = self.inner.lock().unwrap();
        if inner.switch_pending != Some(ack.seq) {
            return;
        }
        inner.switch_pending = None;
        if ack.ok {
            inner.acked_mode = if ack.v1 {
                WorldMode::V1
            } else {
                WorldMode::Steve
            };
            inner.switch_error = None;
        } else {
            inner.acked_mode = WorldMode::Steve;
            inner.requested_mode = WorldMode::Steve;
            inner.switch_error = Some(ack.error.unwrap_or_else(|| "switch refused".into()));
        }
    }

    fn note_pong(&self, pong: &Pong) {
        let ping_id = self.ping_id.load(Ordering::Acquire);
        let ping_ts = self.ping_ts.load(Ordering::Acquire);
        if pong.id == ping_id && pong.ts == ping_ts {
            let now = now_ms();
            self.inner.lock().unwrap().ping_rtt_ms = Some(now.saturating_sub(ping_ts));
        }
    }
}

/// What the game thread hands to the worker.
struct Outgoing {
    queue: VecDeque<Message>,
    /// Binary block section payloads, sent as kind 2 records.
    sections: VecDeque<Vec<u8>>,
    focus: Option<Focus>,
    switch: Option<(bool, ukmc_protocol::message::SwitchReason)>,
    /// The latest world or world_close, resent to every new connection.
    world: Option<Message>,
    world_dirty: bool,
}

/// The game thread's side of the link.
pub struct Outbox {
    outgoing: Mutex<Outgoing>,
}

impl Outbox {
    fn new() -> Self {
        Self {
            outgoing: Mutex::new(Outgoing {
                queue: VecDeque::new(),
                sections: VecDeque::new(),
                focus: None,
                switch: None,
                world: None,
                world_dirty: false,
            }),
        }
    }

    pub fn send(&self, message: Message) {
        let mut outgoing = self.outgoing.lock().unwrap();
        match message {
            Message::World(_) | Message::WorldClose(_) => {
                outgoing.world = Some(message);
                outgoing.world_dirty = true;
            }
            other => outgoing.queue.push_back(other),
        }
    }

    /// Queue one binary block section payload for the plugin.
    pub fn send_section(&self, payload: Vec<u8>) {
        self.outgoing.lock().unwrap().sections.push_back(payload);
    }

    /// The world a freshly connected plugin should hear about at once.
    fn current_world(&self) -> Option<Message> {
        let mut outgoing = self.outgoing.lock().unwrap();
        outgoing.world_dirty = false;
        outgoing.world.clone()
    }

    /// A world message that changed since the last send.
    fn take_world(&self) -> Option<Message> {
        let mut outgoing = self.outgoing.lock().unwrap();
        if !outgoing.world_dirty {
            return None;
        }
        outgoing.world_dirty = false;
        outgoing.world.clone()
    }

    pub fn set_focus(&self, focus: Focus) {
        self.outgoing.lock().unwrap().focus = Some(focus);
    }

    pub fn request_switch(&self, v1: bool, reason: ukmc_protocol::message::SwitchReason) {
        self.outgoing.lock().unwrap().switch = Some((v1, reason));
    }

    fn pop(&self) -> Option<Message> {
        self.outgoing.lock().unwrap().queue.pop_front()
    }

    fn pop_section(&self) -> Option<Vec<u8>> {
        self.outgoing.lock().unwrap().sections.pop_front()
    }

    fn take_focus(&self) -> Option<Focus> {
        self.outgoing.lock().unwrap().focus.take()
    }

    fn take_switch(&self) -> Option<(bool, ukmc_protocol::message::SwitchReason)> {
        self.outgoing.lock().unwrap().switch.take()
    }
}

/// Configuration for one link run. The game uses the defaults; tests set a
/// temporary runtime directory so a real Horizon session is never touched.
#[derive(Clone, Debug, Default)]
pub struct LinkConfig {
    pub runtime_dir: Option<PathBuf>,
}

/// The link worker handle held by the mod.
pub struct Link {
    shared: Arc<Shared>,
    outbox: Arc<Outbox>,
    stop: Arc<AtomicBool>,
    worker: Mutex<Option<JoinHandle<()>>>,
}

impl Default for Link {
    fn default() -> Self {
        Self::new()
    }
}

impl Link {
    pub fn new() -> Self {
        Self {
            shared: Arc::new(Shared::new()),
            outbox: Arc::new(Outbox::new()),
            stop: Arc::new(AtomicBool::new(false)),
            worker: Mutex::new(None),
        }
    }

    pub fn shared(&self) -> Arc<Shared> {
        Arc::clone(&self.shared)
    }

    pub fn outbox(&self) -> Arc<Outbox> {
        Arc::clone(&self.outbox)
    }

    /// Start the worker once. Called from `client_setup`.
    pub fn start(&self, config: LinkConfig) {
        let mut worker = self.worker.lock().unwrap();
        if worker.is_some() {
            return;
        }
        self.stop.store(false, Ordering::SeqCst);
        let shared = Arc::clone(&self.shared);
        let outbox = Arc::clone(&self.outbox);
        let stop = Arc::clone(&self.stop);
        match thread::Builder::new()
            .name("ukmc-link".into())
            .spawn(move || run(config, shared, outbox, stop))
        {
            Ok(handle) => *worker = Some(handle),
            Err(error) => {
                log::error!(target: TARGET, "link worker did not start: {error}");
                self.shared.fail(format!("worker did not start: {error}"));
            }
        }
    }

    /// Stop the worker and join it. Called from `client_stopping`.
    pub fn stop(&self) {
        self.stop.store(true, Ordering::SeqCst);
        if let Some(handle) = self.worker.lock().unwrap().take() {
            let _ = handle.join();
        }
        self.shared.set_status(LinkStatus::Stopped);
    }
}

fn run(config: LinkConfig, shared: Arc<Shared>, outbox: Arc<Outbox>, stop: Arc<AtomicBool>) {
    match Session::open(&config) {
        Ok(mut session) => session.serve(&shared, &outbox, &stop),
        Err(error) => {
            log::error!(target: TARGET, "link did not start: {error}");
            shared.fail(error);
        }
    }
}

/// One mod session: the runtime directory, listener, rendezvous file and frame
/// segment. It survives connections and is cleaned up on stop.
struct Session {
    dir: PathBuf,
    _lock: File,
    listener: TcpListener,
    session: String,
    token: String,
    frame: SegmentMap,
    frame_path: PathBuf,
    segment_size: u64,
    dev: u64,
    ino: u64,
}

impl Session {
    fn open(config: &LinkConfig) -> Result<Self, String> {
        let dir = match &config.runtime_dir {
            Some(path) => path.clone(),
            None => PathBuf::from(format!("/dev/shm/ukmc-{}", effective_uid())),
        };
        let lock = prepare_dir(&dir)?;
        let listener = TcpListener::bind(("127.0.0.1", 0))
            .map_err(|error| format!("cannot listen on loopback: {error}"))?;
        listener
            .set_nonblocking(true)
            .map_err(|error| format!("cannot set the listener nonblocking: {error}"))?;
        let port = listener
            .local_addr()
            .map_err(|error| format!("cannot read the bound port: {error}"))?
            .port();
        let session = random_hex32().map_err(|error| format!("cannot read randomness: {error}"))?;
        let token = random_hex32().map_err(|error| format!("cannot read randomness: {error}"))?;
        let frame_path = dir.join(format!("frame-{session}.bin"));
        let frame = SegmentMap::create(&frame_path, &session, slot_stride(), frame_limits())
            .map_err(|error| format!("cannot create the frame segment: {error}"))?;
        frame
            .validate(&session)
            .map_err(|error| format!("frame segment did not validate: {error}"))?;
        let meta = fs::metadata(&frame_path)
            .map_err(|error| format!("cannot stat the frame segment: {error}"))?;
        let segment_size = meta.len();
        let rendezvous = Rendezvous {
            magic: "UKMC".into(),
            version: 1,
            protocol_min: PROTOCOL_MIN,
            protocol_max: PROTOCOL_VERSION,
            session: session.clone(),
            port,
            token: token.clone(),
            pid: std::process::id(),
        };
        write_rendezvous(&dir, &rendezvous)?;
        note(
            &dir,
            &format!(
                "start mod={MOD_VERSION} port={port} session={session} pid={}",
                std::process::id()
            ),
        );
        log::info!(target: TARGET, "link listening on 127.0.0.1:{port} session={session}");
        Ok(Self {
            dir,
            _lock: lock,
            listener,
            session,
            token,
            frame,
            frame_path,
            segment_size,
            dev: meta.dev(),
            ino: meta.ino(),
        })
    }

    fn serve(&mut self, shared: &Shared, outbox: &Outbox, stop: &AtomicBool) {
        shared.set_status(LinkStatus::Listening {
            port: self
                .listener
                .local_addr()
                .map(|addr| addr.port())
                .unwrap_or(0),
        });
        while !stop.load(Ordering::SeqCst) {
            match self.listener.accept() {
                Ok((stream, peer)) => {
                    log::info!(target: TARGET, "link accepted {peer}");
                    self.connection(stream, shared, outbox, stop);
                }
                Err(error) if error.kind() == io::ErrorKind::WouldBlock => {
                    thread::sleep(Duration::from_millis(10));
                }
                Err(error) => {
                    log::warn!(target: TARGET, "link accept failed: {error}");
                    thread::sleep(Duration::from_millis(100));
                }
            }
        }
        let _ = fs::remove_file(self.dir.join("rendezvous.json"));
        let _ = fs::remove_file(&self.frame_path);
        note(&self.dir, "stop");
        log::info!(target: TARGET, "link worker stopped");
    }

    fn connection(
        &mut self,
        mut stream: TcpStream,
        shared: &Shared,
        outbox: &Outbox,
        stop: &AtomicBool,
    ) {
        let _ = stream.set_nodelay(true);
        let _ = stream.set_nonblocking(false);
        let _ = stream.set_read_timeout(Some(Duration::from_millis(1)));
        let _ = stream.set_write_timeout(Some(Duration::from_millis(1000)));
        shared.set_status(LinkStatus::Handshaking);
        let mut reader = RecordReader::new();
        match self.handshake(&mut stream, &mut reader, shared) {
            Ok((protocol, transport)) => {
                shared.connected(protocol, transport);
                note(
                    &self.dir,
                    &format!("ready protocol={protocol} transport={transport:?}"),
                );
                log::info!(target: TARGET, "link ready protocol={protocol} transport={transport:?}");
                self.active(&mut stream, &mut reader, shared, outbox, stop, transport);
                shared.disconnected();
                shared.set_status(LinkStatus::Listening {
                    port: self
                        .listener
                        .local_addr()
                        .map(|addr| addr.port())
                        .unwrap_or(0),
                });
                log::info!(target: TARGET, "link session ended");
            }
            Err(failure) => {
                note(&self.dir, &format!("rejected {}", failure.code.as_str()));
                let range = (failure.code == ErrorCode::UnsupportedVersion)
                    .then_some((PROTOCOL_MIN, PROTOCOL_VERSION));
                let _ = send_error(&mut stream, &failure, RecordContext::control(), range);
                log::warn!(target: TARGET, "link handshake rejected: {} ({})", failure.detail, failure.code.as_str());
                shared.fail(failure.detail);
                shared.set_status(LinkStatus::Listening {
                    port: self
                        .listener
                        .local_addr()
                        .map(|addr| addr.port())
                        .unwrap_or(0),
                });
            }
        }
    }

    fn handshake(
        &mut self,
        stream: &mut TcpStream,
        reader: &mut RecordReader,
        _shared: &Shared,
    ) -> Result<(u16, Transport), Failure> {
        let deadline = Instant::now() + Duration::from_millis(u64::from(TIMEOUT_MS));
        let (kind, payload) =
            read_record_within(stream, reader, deadline, RecordContext::control())?;
        if kind != RecordKind::Json {
            return Err(Failure::bad_record("hello is not a JSON record"));
        }
        let hello = match decode_message(&payload).map_err(Failure::from)? {
            Message::Hello(hello) => hello,
            other => {
                return Err(Failure::bad_message(format!(
                    "first record is {}, not hello",
                    other.type_name()
                )));
            }
        };
        check_hello(&hello, &self.token)?;
        let range = VersionRange::new(hello.protocol_min, hello.protocol_max)
            .map_err(|error| Failure::bad_message(format!("hello range: {}", error.detail())))?;
        let ours = VersionRange::new(PROTOCOL_MIN, PROTOCOL_VERSION).expect("1..2 is valid");
        let Some(chosen) = ours.negotiate(range) else {
            return Err(Failure::new(
                ErrorCode::UnsupportedVersion,
                format!(
                    "no common version: mod {}..{}, plugin {}..{}",
                    PROTOCOL_MIN, PROTOCOL_VERSION, hello.protocol_min, hello.protocol_max
                ),
            ));
        };
        let transport = hello.transport;
        let welcome = Welcome {
            side: "horizon".into(),
            protocol: chosen,
            session: self.session.clone(),
            transport,
            frame: FrameDescriptor {
                slot_count: 3,
                slot_header_size: 128,
                slot_stride: slot_stride(),
                width_max: FRAME_WIDTH as u16,
                height_max: FRAME_HEIGHT as u16,
                max_planes: MAX_PLANES,
                file: match transport {
                    Transport::Shm => Some(format!("frame-{}.bin", self.session)),
                    Transport::Tcp => None,
                },
                size: match transport {
                    Transport::Shm => Some(self.segment_size),
                    Transport::Tcp => None,
                },
                dev: match transport {
                    Transport::Shm => Some(self.dev.to_string()),
                    Transport::Tcp => None,
                },
                ino: match transport {
                    Transport::Shm => Some(self.ino.to_string()),
                    Transport::Tcp => None,
                },
            },
            heartbeat_ms: HEARTBEAT_MS,
            timeout_ms: TIMEOUT_MS,
            mod_version: MOD_VERSION.into(),
        };
        send_message(stream, &Message::Welcome(welcome), RecordContext::control())?;

        let deadline = Instant::now() + Duration::from_millis(u64::from(TIMEOUT_MS));
        let (kind, payload) =
            read_record_within(stream, reader, deadline, RecordContext::control())?;
        if kind != RecordKind::Json {
            return Err(Failure::bad_record("ready is not a JSON record"));
        }
        let ready = match decode_message(&payload).map_err(Failure::from)? {
            Message::Ready(ready) => ready,
            other => {
                return Err(Failure::bad_message(format!(
                    "second record is {}, not ready",
                    other.type_name()
                )));
            }
        };
        check_ready(
            &ready,
            &self.session,
            transport,
            self.dev,
            self.ino,
            self.segment_size,
        )?;
        send_message(
            stream,
            &Message::ReadyAck(ReadyAck {
                session: self.session.clone(),
            }),
            RecordContext::control(),
        )?;
        Ok((chosen, transport))
    }

    #[allow(clippy::too_many_arguments)]
    fn active(
        &mut self,
        stream: &mut TcpStream,
        reader: &mut RecordReader,
        shared: &Shared,
        outbox: &Outbox,
        stop: &AtomicBool,
        transport: Transport,
    ) {
        let context = RecordContext::session(transport, slot_stride());
        let mut last_rx = Instant::now();
        let mut next_ping = Instant::now() + Duration::from_millis(u64::from(HEARTBEAT_MS));
        let mut ping_id: u32 = 0;
        let mut last_frame_id = 0u64;
        self.frame.reset_session();
        let session_done = AtomicBool::new(false);
        let shm_error: Mutex<Option<ProtocolError>> = Mutex::new(None);
        let mut sent_focus: Option<Focus> = None;
        let mut switch_seq: u64 = 0;
        let mut reset_seq: u64 = 0;
        let mut switch_ack_deadline: Option<Instant> = None;

        if let Some(focus) = outbox.take_focus()
            && send_message(stream, &Message::Focus(focus.clone()), context).is_ok()
        {
            sent_focus = Some(focus);
        }
        if let Some(world) = outbox.current_world() {
            let _ = send_message(stream, &world, context);
        }

        let frame_map = &mut self.frame;
        let dir = &self.dir;
        thread::scope(|scope| {
            if transport == Transport::Shm {
                let done = &session_done;
                let shm_err = &shm_error;
                let _ = thread::Builder::new()
                    .name("ukmc-shm-frame".into())
                    .spawn_scoped(scope, move || {
                        while !done.load(Ordering::Acquire) && !stop.load(Ordering::Acquire) {
                            match frame_map.take() {
                                Ok(Some(frame)) => shared.set_frame(frame),
                                Ok(None) => thread::sleep(Duration::from_millis(2)),
                                Err(error) => {
                                    *shm_err.lock().unwrap() = Some(error);
                                    return;
                                }
                            }
                        }
                    });
            }

            (|| {
                loop {
                    if stop.load(Ordering::SeqCst) {
                        let _ = send_message(
                            stream,
                            &Message::Bye(Bye {
                                reason: "shutdown".into(),
                            }),
                            context,
                        );
                        log::info!(target: TARGET, "link stopped by the mod");
                        return;
                    }
                    if let Some(focus) = outbox.take_focus()
                        && sent_focus.as_ref() != Some(&focus)
                        && send_message(stream, &Message::Focus(focus.clone()), context).is_ok()
                    {
                        sent_focus = Some(focus);
                    }
                    if let Some((v1, reason)) = outbox.take_switch() {
                        if switch_ack_deadline.is_none() {
                            switch_seq += 1;
                            let request = Switch {
                                seq: switch_seq,
                                v1,
                                reason,
                            };
                            if send_message(stream, &Message::Switch(request), context).is_ok() {
                                shared.begin_switch(switch_seq);
                                switch_ack_deadline =
                                    Some(Instant::now() + Duration::from_millis(1000));
                            }
                        } else {
                            // One request in flight: keep the newest wish for later.
                            outbox.outgoing.lock().unwrap().switch = Some((v1, reason));
                        }
                    }
                    if let Some(world) = outbox.take_world()
                        && let Err(error) = send_message(stream, &world, context)
                    {
                        note(
                            dir,
                            &format!("send failed {}: {}", error.code.as_str(), error.detail),
                        );
                        return;
                    }
                    while let Some(message) = outbox.pop() {
                        if let Err(error) = send_message(stream, &message, context) {
                            note(
                                dir,
                                &format!("send failed {}: {}", error.code.as_str(), error.detail),
                            );
                            return;
                        }
                    }
                    while let Some(payload) = outbox.pop_section() {
                        if let Err(error) =
                            send_record(stream, RecordKind::Section, &payload, context)
                        {
                            note(
                                dir,
                                &format!(
                                    "section send failed {}: {}",
                                    error.code.as_str(),
                                    error.detail
                                ),
                            );
                            return;
                        }
                    }

                    // Drain any already-buffered records so 200+ Hz State poses are
                    // never delayed behind earlier records in the buffer.
                    for pass in 0..32 {
                        let next = if pass == 0 {
                            reader.next(stream, context)
                        } else {
                            reader
                                .take_record(context)
                                .map(|opt| opt.unwrap_or(NextRecord::Idle))
                        };
                        match next {
                            Ok(NextRecord::Record(kind, payload)) => {
                                last_rx = Instant::now();
                                match kind {
                                    RecordKind::Json => {
                                        match handle_json(&payload, shared, stream, context) {
                                            Ok(Keep::Keep) => {}
                                            Ok(Keep::Close) => return,
                                            Err(failure) => {
                                                let _ = send_error(stream, &failure, context, None);
                                                shared.fail(failure.detail.clone());
                                                log::warn!(target: TARGET, "link protocol error: {}", failure.detail);
                                                return;
                                            }
                                        }
                                    }
                                    RecordKind::Frame => {
                                        match crate::frame::tcp_frame(
                                            &payload,
                                            &frame_limits(),
                                            last_frame_id,
                                        ) {
                                            Ok(Some(frame)) => {
                                                last_frame_id = frame.id;
                                                shared.set_frame(frame);
                                            }
                                            Ok(None) => {}
                                            Err(error) => {
                                                let failure = Failure::frame(error);
                                                let _ = send_error(stream, &failure, context, None);
                                                shared.fail(failure.detail.clone());
                                                return;
                                            }
                                        }
                                    }
                                    RecordKind::Section => {
                                        // Block sections belong to the world path, not this link layer.
                                    }
                                    RecordKind::Effects => match decode_effects(&payload) {
                                        Ok(effects) => shared.accept_effects(effects),
                                        Err(error) => {
                                            let failure = Failure::from(error);
                                            let _ = send_error(stream, &failure, context, None);
                                            shared.fail(failure.detail.clone());
                                            log::warn!(target: TARGET, "link effects error: {}", failure.detail);
                                            return;
                                        }
                                    },
                                }
                            }
                            Ok(NextRecord::Idle) => break,
                            Ok(NextRecord::Closed) => {
                                log::info!(target: TARGET, "link peer closed the connection");
                                return;
                            }
                            Err(failure) => {
                                let _ = send_error(stream, &failure, context, None);
                                shared.fail(failure.detail.clone());
                                log::warn!(target: TARGET, "link read failed: {}", failure.detail);
                                return;
                            }
                        }
                    }

                    if let Some(error) = shm_error.lock().unwrap().take() {
                        let failure = Failure::frame(error);
                        let _ = send_error(stream, &failure, context, None);
                        shared.fail(failure.detail.clone());
                        return;
                    }

                    if let Some(deadline) = switch_ack_deadline {
                        if shared.inner.lock().unwrap().switch_pending.is_none() {
                            switch_ack_deadline = None;
                        } else if Instant::now() >= deadline {
                            switch_ack_deadline = None;
                            let mut inner = shared.inner.lock().unwrap();
                            if inner.switch_pending.take().is_some() {
                                inner.requested_mode = WorldMode::Steve;
                                inner.acked_mode = WorldMode::Steve;
                                inner.switch_error =
                                    Some("switch acknowledgement timed out".into());
                                drop(inner);
                                reset_seq += 1;
                                let _ = send_message(
                                    stream,
                                    &Message::InputReset(ukmc_protocol::message::InputReset {
                                        seq: reset_seq,
                                        reason: ukmc_protocol::message::ResetReason::SwitchToSteve,
                                    }),
                                    context,
                                );
                            }
                        }
                    }

                    let now = Instant::now();
                    if now >= next_ping {
                        ping_id = ping_id.wrapping_add(1);
                        let last_ping_ts = now_ms();
                        shared.ping_id.store(ping_id, Ordering::Release);
                        shared.ping_ts.store(last_ping_ts, Ordering::Release);
                        let ping = Message::Ping(Ping {
                            id: ping_id,
                            ts: last_ping_ts,
                        });
                        if send_message(stream, &ping, context).is_err() {
                            return;
                        }
                        next_ping = now + Duration::from_millis(u64::from(HEARTBEAT_MS));
                    }
                    if last_rx.elapsed() > Duration::from_millis(u64::from(TIMEOUT_MS)) {
                        let failure = Failure::new(
                            ErrorCode::Timeout,
                            format!("no record for {TIMEOUT_MS} ms"),
                        );
                        let _ = send_error(stream, &failure, context, None);
                        shared.fail(failure.detail.clone());
                        return;
                    }
                }
            })();
            session_done.store(true, Ordering::Release);
        });
    }
}

enum Keep {
    Keep,
    Close,
}

fn handle_json(
    payload: &[u8],
    shared: &Shared,
    stream: &mut TcpStream,
    context: RecordContext,
) -> Result<Keep, Failure> {
    let message = decode_message(payload).map_err(Failure::from)?;
    match message {
        Message::Ping(ping) => {
            let pong = Message::Pong(Pong {
                id: ping.id,
                ts: ping.ts,
            });
            send_message(stream, &pong, context)?;
        }
        Message::Pong(pong) => shared.note_pong(&pong),
        Message::Pause(pause) => {
            log::info!(target: TARGET, "ULTRAKILL paused: {}", pause.paused);
        }
        Message::State(state) => shared.accept_state(state),
        Message::Hud(hud) => shared.accept_hud(hud),
        Message::Effects(effects) => shared.accept_effects(effects),
        Message::SwitchAck(ack) => shared.accept_switch_ack(ack),
        Message::Bye(bye) => {
            log::info!(target: TARGET, "link peer said bye: {}", bye.reason);
            return Ok(Keep::Close);
        }
        Message::Error(error) => {
            let detail = format!("{}: {}", error.code.as_str(), error.message);
            shared.fail(detail.clone());
            log::warn!(target: TARGET, "link peer error: {detail}");
            return Ok(Keep::Close);
        }
        other => {
            return Err(Failure::bad_message(format!(
                "unexpected {} from the plugin",
                other.type_name()
            )));
        }
    }
    Ok(Keep::Keep)
}

fn check_hello(hello: &Hello, token: &str) -> Result<(), Failure> {
    if !constant_time_eq(hello.token.as_bytes(), token.as_bytes()) {
        return Err(Failure::new(ErrorCode::AuthFailed, "token mismatch"));
    }
    if hello.side != "ultrakill" {
        return Err(Failure::bad_message(format!(
            "hello side is {:?}, expected \"ultrakill\"",
            hello.side
        )));
    }
    Ok(())
}

fn check_ready(
    ready: &Ready,
    session: &str,
    transport: Transport,
    dev: u64,
    ino: u64,
    size: u64,
) -> Result<(), Failure> {
    if ready.session != session {
        return Err(Failure::new(
            ErrorCode::HandshakeFailed,
            "ready session does not match the mod session",
        ));
    }
    if ready.transport != transport {
        return Err(Failure::bad_message(format!(
            "ready transport {:?} does not match welcome {transport:?}",
            ready.transport
        )));
    }
    match (transport, &ready.mapping) {
        (Transport::Tcp, Some(_)) => {
            return Err(Failure::bad_message("tcp ready carries a mapping"));
        }
        (Transport::Tcp, None) => {}
        (Transport::Shm, None) => {
            return Err(Failure::bad_message("shm ready has no mapping"));
        }
        (Transport::Shm, Some(mapping)) => {
            // Under Proton/Wine on Linux, GetFileInformationByHandle reports
            // VolumeSerialNumber = 0 ("0") for /dev/shm files while FileIndex
            // and FileSize still match Linux's st_ino and st_size. The plugin
            // also verifies the 128-bit random session id in the segment header.
            let dev_ok = mapping.dev == dev.to_string() || mapping.dev == "0";
            if !dev_ok || mapping.ino != ino.to_string() || mapping.size != size {
                return Err(Failure::new(
                    ErrorCode::MappingMismatch,
                    format!(
                        "mapping identity {}/{}/{} does not match {dev}/{ino}/{size}",
                        mapping.dev, mapping.ino, mapping.size
                    ),
                ));
            }
        }
    }
    Ok(())
}

/// A protocol or transport failure with the code the peer is told.
struct Failure {
    code: ErrorCode,
    detail: String,
}

impl Failure {
    fn new(code: ErrorCode, detail: impl Into<String>) -> Self {
        Self {
            code,
            detail: detail.into(),
        }
    }

    fn bad_message(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::BadMessage, detail)
    }

    fn bad_record(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::BadRecord, detail)
    }

    fn frame(error: ProtocolError) -> Self {
        Self::new(error.code(), error.detail().to_owned())
    }
}

impl From<ProtocolError> for Failure {
    fn from(error: ProtocolError) -> Self {
        Self {
            code: error.code(),
            detail: error.detail().to_owned(),
        }
    }
}

impl From<io::Error> for Failure {
    fn from(error: io::Error) -> Self {
        Self::new(ErrorCode::InternalError, error.to_string())
    }
}

fn send_message(
    stream: &mut TcpStream,
    message: &Message,
    context: RecordContext,
) -> Result<(), Failure> {
    let payload = encode_message(message).map_err(Failure::from)?;
    send_record(stream, RecordKind::Json, &payload, context)
}

fn send_record(
    stream: &mut TcpStream,
    kind: RecordKind,
    payload: &[u8],
    context: RecordContext,
) -> Result<(), Failure> {
    let record = encode_record(kind, payload, context).map_err(Failure::from)?;
    stream.write_all(&record).map_err(Failure::from)
}

fn send_error(
    stream: &mut TcpStream,
    failure: &Failure,
    context: RecordContext,
    range: Option<(u16, u16)>,
) -> io::Result<()> {
    let (min, max) = match range {
        Some((min, max)) => (Some(min), Some(max)),
        None => (None, None),
    };
    let message = Message::Error(ErrorMessage {
        code: failure.code,
        min,
        max,
        message: failure.detail.chars().take(256).collect(),
    });
    let payload = encode_message(&message)
        .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error.detail().to_owned()))?;
    let record = encode_record(RecordKind::Json, &payload, context)
        .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error.detail().to_owned()))?;
    stream.write_all(&record)
}

enum NextRecord {
    Record(RecordKind, Vec<u8>),
    Idle,
    Closed,
}

/// A stream reader that never allocates a payload before its header passed
/// the kind's cap.
struct RecordReader {
    buffer: Vec<u8>,
    cursor: usize,
}

impl RecordReader {
    fn new() -> Self {
        Self {
            buffer: Vec::new(),
            cursor: 0,
        }
    }

    fn next(
        &mut self,
        stream: &mut TcpStream,
        context: RecordContext,
    ) -> Result<NextRecord, Failure> {
        if let Some(record) = self.take_record(context)? {
            return Ok(record);
        }
        let mut chunk = [0u8; 65536];
        match stream.read(&mut chunk) {
            Ok(0) => return Ok(NextRecord::Closed),
            Ok(n) => self.buffer.extend_from_slice(&chunk[..n]),
            Err(error)
                if error.kind() == io::ErrorKind::WouldBlock
                    || error.kind() == io::ErrorKind::TimedOut =>
            {
                return Ok(NextRecord::Idle);
            }
            Err(error) => return Err(Failure::from(error)),
        }
        match self.take_record(context)? {
            Some(record) => Ok(record),
            None => Ok(NextRecord::Idle),
        }
    }

    fn take_record(&mut self, context: RecordContext) -> Result<Option<NextRecord>, Failure> {
        let available = self.buffer.len() - self.cursor;
        if available < ukmc_protocol::record::RECORD_HEADER_SIZE {
            return Ok(None);
        }
        let start = self.cursor;
        let header = RecordHeader::decode(
            &self.buffer[start..start + ukmc_protocol::record::RECORD_HEADER_SIZE],
        )
        .map_err(Failure::from)?;
        header.check_length(context).map_err(Failure::from)?;
        let end = start + ukmc_protocol::record::RECORD_HEADER_SIZE + header.length as usize;
        if self.buffer.len() < end {
            return Ok(None);
        }
        let payload = self.buffer[start + ukmc_protocol::record::RECORD_HEADER_SIZE..end].to_vec();
        self.cursor = end;
        if self.cursor == self.buffer.len() {
            self.buffer.clear();
            self.cursor = 0;
        } else if self.cursor >= 65536 {
            self.buffer.drain(..self.cursor);
            self.cursor = 0;
        }
        Ok(Some(NextRecord::Record(header.kind, payload)))
    }
}

fn read_record_within(
    stream: &mut TcpStream,
    reader: &mut RecordReader,
    deadline: Instant,
    context: RecordContext,
) -> Result<(RecordKind, Vec<u8>), Failure> {
    loop {
        match reader.next(stream, context)? {
            NextRecord::Record(kind, payload) => return Ok((kind, payload)),
            NextRecord::Idle => {
                if Instant::now() >= deadline {
                    return Err(Failure::new(
                        ErrorCode::Timeout,
                        "handshake record did not arrive in time",
                    ));
                }
                thread::sleep(Duration::from_millis(5));
            }
            NextRecord::Closed => {
                return Err(Failure::new(
                    ErrorCode::HandshakeFailed,
                    "peer closed during the handshake",
                ));
            }
        }
    }
}

/// Create and lock the private runtime directory, then remove stale session files.
fn prepare_dir(dir: &Path) -> Result<File, String> {
    match fs::symlink_metadata(dir) {
        Ok(meta) if meta.file_type().is_symlink() || !meta.is_dir() => {
            return Err(format!(
                "unsafe runtime directory {}: not a real directory",
                dir.display()
            ));
        }
        Ok(_) => {}
        Err(error) if error.kind() == io::ErrorKind::NotFound => {
            fs::create_dir(dir)
                .map_err(|error| format!("cannot create {}: {error}", dir.display()))?;
        }
        Err(error) => return Err(format!("cannot inspect {}: {error}", dir.display())),
    }
    fs::set_permissions(dir, fs::Permissions::from_mode(0o700))
        .map_err(|error| format!("cannot set the runtime directory mode: {error}"))?;
    let dir_file = OpenOptions::new()
        .read(true)
        .custom_flags(0o200000 | 0o400000) // O_DIRECTORY | O_NOFOLLOW
        .open(dir)
        .map_err(|error| format!("cannot open {}: {error}", dir.display()))?;
    let meta = dir_file
        .metadata()
        .map_err(|error| format!("cannot stat {}: {error}", dir.display()))?;
    if !meta.is_dir() || meta.uid() != effective_uid() || meta.mode() & 0o777 != 0o700 {
        return Err(format!(
            "unsafe runtime directory {}: owner or mode mismatch",
            dir.display()
        ));
    }
    let lock = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .mode(0o600)
        .custom_flags(0o400000) // O_NOFOLLOW
        .open(dir.join("lock"))
        .map_err(|error| format!("cannot open the runtime lock: {error}"))?;
    let lock_meta = lock
        .metadata()
        .map_err(|error| format!("cannot stat the runtime lock: {error}"))?;
    if !lock_meta.is_file() || lock_meta.mode() & 0o777 != 0o600 {
        return Err("unsafe runtime lock: not a 0600 regular file".into());
    }
    // SAFETY: flock on our own descriptor.
    let rc = unsafe { flock(lock.as_raw_fd(), LOCK_EX | LOCK_NB) };
    if rc != 0 {
        return Err("busy: another mod session holds the runtime lock".into());
    }
    for entry in
        fs::read_dir(dir).map_err(|error| format!("cannot list {}: {error}", dir.display()))?
    {
        let entry = entry.map_err(|error| format!("cannot list {}: {error}", dir.display()))?;
        let name = entry.file_name();
        let name = name.to_string_lossy();
        if name == "rendezvous.json" || name == "rendezvous.json.tmp" || name.starts_with("frame-")
        {
            let _ = fs::remove_file(entry.path());
        }
    }
    Ok(lock)
}

fn write_rendezvous(dir: &Path, rendezvous: &Rendezvous) -> Result<(), String> {
    let bytes = rendezvous
        .encode()
        .map_err(|error| format!("cannot encode the rendezvous file: {}", error.detail()))?;
    let tmp = dir.join("rendezvous.json.tmp");
    let final_path = dir.join("rendezvous.json");
    {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(0o600)
            .open(&tmp)
            .map_err(|error| format!("cannot create the rendezvous file: {error}"))?;
        file.write_all(&bytes)
            .map_err(|error| format!("cannot write the rendezvous file: {error}"))?;
        file.sync_all()
            .map_err(|error| format!("cannot sync the rendezvous file: {error}"))?;
    }
    fs::rename(&tmp, &final_path)
        .map_err(|error| format!("cannot publish the rendezvous file: {error}"))
}

fn note(dir: &Path, line: &str) {
    note_file(dir, "lifecycle.log", line);
}

/// Append one line to a file log in the mod's runtime directory.
fn note_file(dir: &Path, file: &str, line: &str) {
    if let Ok(mut log) = OpenOptions::new()
        .create(true)
        .append(true)
        .mode(0o600)
        .open(dir.join(file))
    {
        let _ = writeln!(log, "{} {line}", now_ms());
    }
}

/// Append a diagnostic line to clip.log. Horizon 7ec3f5b does not surface
/// native `log` lines, so a line that must be caught in a normal run is
/// written to a file as well as through the log facade.
pub(crate) fn note_clip(line: &str) {
    let dir = PathBuf::from(format!("/dev/shm/ukmc-{}", effective_uid()));
    note_file(&dir, "clip.log", line);
}

fn effective_uid() -> u32 {
    // SAFETY: geteuid has no preconditions.
    unsafe { geteuid() }
}

fn random_hex32() -> io::Result<String> {
    let mut bytes = [0u8; 16];
    File::open("/dev/urandom")?.read_exact(&mut bytes)?;
    let mut text = String::with_capacity(32);
    for byte in bytes {
        text.push_str(&format!("{byte:02x}"));
    }
    Ok(text)
}

fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    if left.len() != right.len() {
        return false;
    }
    let mut difference = 0u8;
    for (a, b) in left.iter().zip(right) {
        difference |= a ^ b;
    }
    difference == 0
}

fn now_ms() -> u64 {
    use std::sync::OnceLock;
    static START: OnceLock<Instant> = OnceLock::new();
    START.get_or_init(Instant::now).elapsed().as_millis() as u64
}

const LOCK_EX: i32 = 2;
const LOCK_NB: i32 = 4;

unsafe extern "C" {
    fn flock(fd: i32, operation: i32) -> i32;
    fn geteuid() -> u32;
}

#[cfg(test)]
mod tests;
