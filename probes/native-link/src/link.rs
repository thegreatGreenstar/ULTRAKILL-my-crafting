// SPDX-License-Identifier: MIT
//! The Horizon half of the version 1 link: create the private runtime
//! directory, publish a rendezvous file, accept one loopback connection,
//! complete the handshake, then send input and log the state that comes back.
//!
//! The proof uses the TCP transport. The shared frame mapping is a separate
//! proof (issue #21), so `welcome.frame` carries no file identity here.
//!
//! Only `log` is a dependency: the JSON in this file is the small subset the
//! protocol needs, written and read locally so the proof does not depend on a
//! serializer crate.

use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::os::unix::fs::{OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::sync::{Once, OnceLock};
use std::time::{Duration, Instant};

use self::json::Json;

const PROTOCOL_MIN: u16 = 1;
const PROTOCOL_MAX: u16 = 1;
const HEARTBEAT_MS: u64 = 500;
const TIMEOUT_MS: u64 = 5000;
const MOD_NAME: &str = "ukmc_native_link 0.1.0";
const JSON_MAX: usize = 16384;
const FRAME_WIDTH: u32 = 1024;
const FRAME_HEIGHT: u32 = 576;

/// Runs the link server once for the process lifetime of the mod.
#[derive(Default)]
pub struct LinkProbe;

impl LinkProbe {
    pub fn start(&self) {
        static START: Once = Once::new();
        START.call_once(|| {
            std::thread::spawn(|| {
                if let Err(error) = run() {
                    note(&format!("UKMC_LINK stopped: {error}"));
                }
            });
        });
    }
}

/// Horizon does not surface native mod log lines in the game log, so every
/// proof line is also appended to `native-proof.log` beside the rendezvous
/// file. The host reads it directly.
static TRANSCRIPT: OnceLock<PathBuf> = OnceLock::new();

fn note(text: &str) {
    log::info!("{text}");
    if let Some(path) = TRANSCRIPT.get()
        && let Ok(mut file) = OpenOptions::new().create(true).append(true).mode(0o600).open(path)
    {
        let _ = writeln!(file, "{text}");
    }
}


fn run() -> io::Result<()> {
    let uid = effective_uid()?;
    let dir = PathBuf::from(format!("/dev/shm/ukmc-{uid}"));
    let _lock = prepare_dir(&dir)?;
    let transcript = dir.join("native-proof.log");
    let _ = fs::write(&transcript, b"");
    let _ = TRANSCRIPT.set(transcript);

    let listener = TcpListener::bind(("127.0.0.1", 0))?;
    let port = listener.local_addr()?.port();
    let session = random_hex()?;
    let token = random_hex()?;
    write_rendezvous(&dir, port, &session, &token)?;
    note(&format!(
        "UKMC_LINK mod listening port={port} session={session} pid={}",
        std::process::id()
    ));

    let (mut stream, peer) = listener.accept()?;
    note(&format!("UKMC_LINK accepted peer={peer}"));
    stream.set_nodelay(true)?;
    // The handshake allows 5000 ms per record; the short timeout is for the
    // exchange loop, which needs to wake up to send its script.
    stream.set_read_timeout(Some(Duration::from_millis(5000)))?;

    let result = serve(&mut stream, &session, &token);
    match &result {
        Ok(summary) => {
            note(&format!("UKMC_LINK done {summary}"));
            let _ = write_json(&mut stream, &format!("{{\"t\":\"bye\",\"reason\":\"proof complete\"}}"));
        }
        Err(error) => {
            let message = escape(&error.to_string());
            let _ = write_json(
                &mut stream,
                &format!("{{\"t\":\"error\",\"code\":\"internal_error\",\"message\":\"{message}\"}}"),
            );
        }
    }
    cleanup(&dir);
    result.map(|_| ())
}

/// Creates the runtime directory and takes its lifetime lock.
fn prepare_dir(dir: &Path) -> io::Result<File> {
    match fs::symlink_metadata(dir) {
        Ok(meta) if meta.file_type().is_symlink() || !meta.is_dir() => {
            return Err(io::Error::new(io::ErrorKind::Other, "runtime path is not a real directory"));
        }
        Ok(_) => {}
        Err(error) if error.kind() == io::ErrorKind::NotFound => {
            fs::create_dir(dir)?;
        }
        Err(error) => return Err(error),
    }
    fs::set_permissions(dir, fs::Permissions::from_mode(0o700))?;

    let lock = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .mode(0o600)
        .open(dir.join("lock"))?;
    let rc = unsafe { flock(std::os::unix::io::AsRawFd::as_raw_fd(&lock), LOCK_EX | LOCK_NB) };
    if rc != 0 {
        return Err(io::Error::new(io::ErrorKind::WouldBlock, "another mod holds the runtime lock"));
    }

    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let name = entry.file_name();
        let name = name.to_string_lossy();
        if name == "rendezvous.json" || name == "rendezvous.json.tmp" || name.starts_with("frame-") {
            let _ = fs::remove_file(entry.path());
        }
    }
    Ok(lock)
}

fn cleanup(dir: &Path) {
    let _ = fs::remove_file(dir.join("rendezvous.json"));
}

fn write_rendezvous(dir: &Path, port: u16, session: &str, token: &str) -> io::Result<()> {
    let value = format!(
        "{{\"magic\":\"UKMC\",\"version\":1,\"protocol_min\":{PROTOCOL_MIN},\
         \"protocol_max\":{PROTOCOL_MAX},\"session\":\"{session}\",\"port\":{port},\
         \"token\":\"{token}\",\"pid\":{}}}",
        std::process::id()
    );
    let tmp = dir.join("rendezvous.json.tmp");
    let final_path = dir.join("rendezvous.json");
    {
        let mut file = OpenOptions::new().write(true).create_new(true).mode(0o600).open(&tmp)?;
        file.write_all(value.as_bytes())?;
        file.sync_all()?;
    }
    fs::rename(tmp, final_path)
}

fn serve(stream: &mut TcpStream, session: &str, token: &str) -> io::Result<String> {
    // Handshake: hello, welcome, ready, ready_ack.
    let hello = read_json(stream)?;
    if hello.get("t").and_then(Json::as_str) != Some("hello") {
        fail(stream, "bad_message", "first record is not hello")?;
        return Err(invalid("first record is not hello"));
    }
    let peer_token = hello.get("token").and_then(Json::as_str).unwrap_or("");
    if !constant_time_eq(peer_token.as_bytes(), token.as_bytes()) {
        fail(stream, "auth_failed", "token mismatch")?;
        return Err(io::Error::new(io::ErrorKind::PermissionDenied, "token mismatch"));
    }
    if hello.get("side").and_then(Json::as_str) != Some("ultrakill") {
        fail(stream, "bad_message", "wrong side")?;
        return Err(invalid("wrong side"));
    }
    let min = hello.get("protocol_min").and_then(Json::as_u64).unwrap_or(0) as u16;
    let max = hello.get("protocol_max").and_then(Json::as_u64).unwrap_or(0) as u16;
    if min > max {
        fail(stream, "bad_message", "protocol_min above protocol_max")?;
        return Err(invalid("bad version range"));
    }
    let chosen = PROTOCOL_MAX.min(max);
    if chosen < PROTOCOL_MIN.max(min) {
        let _ = write_json(
            stream,
            &format!(
                "{{\"t\":\"error\",\"code\":\"unsupported_version\",\"min\":{PROTOCOL_MIN},\"max\":{PROTOCOL_MAX}}}"
            ),
        );
        return Err(invalid("no common protocol version"));
    }
    let transport = hello.get("transport").and_then(Json::as_str).unwrap_or("");
    if transport != "tcp" {
        fail(stream, "transport_unavailable", "this proof serves tcp only")?;
        return Err(invalid("unsupported transport"));
    }
    note(&format!(
        "UKMC_LINK hello plugin={} game={} pid={} protocol={min}..{max} transport={transport}",
        hello.get("plugin").and_then(Json::as_str).unwrap_or("?"),
        hello.get("game").and_then(Json::as_str).unwrap_or("?"),
        hello.get("pid").and_then(Json::as_u64).unwrap_or(0),
    ));

    let max_plane = FRAME_WIDTH as u64 * FRAME_HEIGHT as u64 * 4;
    let stride = (128 + max_plane).div_ceil(64) * 64;
    write_json(
        stream,
        &format!(
            "{{\"t\":\"welcome\",\"side\":\"horizon\",\"protocol\":{chosen},\
             \"session\":\"{session}\",\"transport\":\"tcp\",\
             \"frame\":{{\"slot_count\":3,\"slot_header_size\":128,\"slot_stride\":{stride},\
             \"width_max\":{FRAME_WIDTH},\"height_max\":{FRAME_HEIGHT},\"max_planes\":3}},\
             \"heartbeat_ms\":{HEARTBEAT_MS},\"timeout_ms\":{TIMEOUT_MS},\"mod\":\"{MOD_NAME}\"}}"
        ),
    )?;

    let ready = read_json(stream)?;
    if ready.get("t").and_then(Json::as_str) != Some("ready") {
        fail(stream, "bad_message", "expected ready")?;
        return Err(invalid("expected ready"));
    }
    if ready.get("session").and_then(Json::as_str) != Some(session) {
        fail(stream, "handshake_failed", "session mismatch")?;
        return Err(invalid("session mismatch"));
    }
    if ready.get("transport").and_then(Json::as_str) != Some("tcp") || ready.get("mapping").is_some() {
        fail(stream, "protocol_error", "tcp ready must carry no mapping")?;
        return Err(invalid("bad ready"));
    }
    write_json(stream, &format!("{{\"t\":\"ready_ack\",\"session\":\"{session}\"}}"))?;
    note(&format!("UKMC_LINK handshake complete protocol={chosen} session={session}"));

    exchange(stream)
}

/// After the handshake: announce the world, take focus, send input on a
/// schedule, answer heartbeats and log every state message.
fn exchange(stream: &mut TcpStream) -> io::Result<String> {
    stream.set_read_timeout(Some(Duration::from_millis(100)))?;
    let started = Instant::now();
    let mut next_ping = Duration::ZERO;
    let mut ping_id: u32 = 0;
    let mut input_seq: u64 = 0;
    let mut sent = 0usize;
    let mut states = 0usize;
    let mut first_pos = String::from("null");
    let mut last_pos = String::from("null");

    write_json(
        stream,
        "{\"t\":\"world\",\"id\":1,\"dimension\":\"minecraft:overworld\",\
         \"min_y\":-64,\"max_y\":320,\"at\":[0.0,64.0,0.0]}",
    )?;
    write_json(stream, "{\"t\":\"focus\",\"focused\":true,\"playing\":true}")?;

    // The proof script: hold forward, then fire, then release, for a few
    // seconds while state comes back.
    let script = [
        (Duration::from_millis(500), "forward"),
        (Duration::from_millis(1800), "weapon_1"),
        (Duration::from_millis(2000), "fire"),
        (Duration::from_millis(2500), ""),
    ];
    let finish = Duration::from_millis(6000);
    let deadline = Duration::from_secs(300);
    let mut game_ready: Option<Instant> = None;
    let mut buffer = [0u8; 4096];
    let mut pending: Vec<u8> = Vec::new();

    while started.elapsed() < deadline {
        if started.elapsed() >= next_ping {
            ping_id = ping_id.wrapping_add(1);
            let ts = started.elapsed().as_millis() as u64;
            write_json(
                stream,
                &format!("{{\"t\":\"ping\",\"id\":{ping_id},\"ts\":{ts}}}"),
            )?;
            next_ping = started.elapsed() + Duration::from_millis(HEARTBEAT_MS);
        }

        // Input starts only once the plugin reports a live game state, so the
        // game is in the world and the injected keys can act.
        if let Some(ready) = game_ready {
            let elapsed = ready.elapsed();
            while sent < script.len() && elapsed >= script[sent].0 {
                let action = script[sent].1;
                input_seq += 1;
                let (movement, actions) = match action {
                    "forward" => ("1.0", "[\"forward\"]"),
                    "weapon_1" => ("0.0", "[\"weapon_1\"]"),
                    "fire" => ("0.0", "[\"fire\"]"),
                    _ => ("0.0", "[]"),
                };
                write_json(
                    stream,
                    &format!(
                        "{{\"t\":\"input\",\"seq\":{input_seq},\"move\":[0.0,{movement}],\
                         \"look\":[0.0,0.0],\"wheel\":0,\"actions\":{actions}}}"
                    ),
                )?;
                note(&format!("UKMC_LINK sent input seq={input_seq} action={action:?}"));
                sent += 1;
            }
            if elapsed >= finish {
                break;
            }
        }

        match stream.read(&mut buffer) {
            Ok(0) => return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "peer closed")),
            Ok(n) => {
                pending.extend_from_slice(&buffer[..n]);
                while let Some(message) = take_record(&mut pending)? {
                    match message.get("t").and_then(Json::as_str).unwrap_or("") {
                        "state" => {
                            states += 1;
                            if game_ready.is_none() {
                                game_ready = Some(Instant::now());
                                note("UKMC_LINK first state, starting input script");
                            }
                            let pos = message.get("pos").map(Json::render).unwrap_or_default();
                            if states == 1 {
                                first_pos = pos.clone();
                            }
                            last_pos = pos.clone();
                            if states <= 3 || states % 10 == 0 {
                                note(&format!(
                                    "UKMC_LINK state seq={} world={} mode={} pos={} vel={} ground={}",
                                    message.get("seq").map(Json::render).unwrap_or_default(),
                                    message.get("world_id").map(Json::render).unwrap_or_default(),
                                    message.get("mode").map(Json::render).unwrap_or_default(),
                                    pos,
                                    message.get("velocity").map(Json::render).unwrap_or_default(),
                                    message.get("on_ground").map(Json::render).unwrap_or_default(),
                                ));
                            }
                        }
                        "hud" => log::info!("UKMC_LINK hud health={}",
                            message.get("health").map(Json::render).unwrap_or_default()),
                        "switch_ack" => log::info!("UKMC_LINK switch_ack {}", message.render()),
                        "pong" => {}
                        "ping" => {
                            let id = message.get("id").map(Json::render).unwrap_or_default();
                            let ts = message.get("ts").map(Json::render).unwrap_or_default();
                            write_json(
                                stream,
                                &format!("{{\"t\":\"pong\",\"id\":{id},\"ts\":{ts}}}"),
                            )?;
                        }
                        "bye" => return Ok(format!("bye after {states} state messages")),
                        "error" => {
                            return Err(io::Error::new(
                                io::ErrorKind::ConnectionAborted,
                                format!("peer error: {}", message.render()),
                            ));
                        }
                        other => log::info!("UKMC_LINK ignored message t={other}"),
                    }
                }
            }
            Err(error) if error.kind() == io::ErrorKind::WouldBlock
                || error.kind() == io::ErrorKind::TimedOut => {}
            Err(error) => return Err(error),
        }
    }

    if game_ready.is_none() {
        return Err(invalid("no state from the plugin within 300 seconds"));
    }
    Ok(format!("states={states} first_pos={first_pos} last_pos={last_pos}"))
}

fn fail(stream: &mut TcpStream, code: &str, message: &str) -> io::Result<()> {
    write_json(
        stream,
        &format!(
            "{{\"t\":\"error\",\"code\":\"{code}\",\"message\":\"{}\"}}",
            escape(message)
        ),
    )
}

fn write_json(stream: &mut TcpStream, text: &str) -> io::Result<()> {
    let payload = text.as_bytes();
    if payload.len() < 2 || payload.len() > JSON_MAX {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "JSON record out of range"));
    }
    let mut record = Vec::with_capacity(12 + payload.len());
    record.extend_from_slice(b"UKMC");
    record.push(1); // kind: JSON
    record.push(0); // flags
    record.extend_from_slice(&0u16.to_le_bytes());
    record.extend_from_slice(&(payload.len() as u32).to_le_bytes());
    record.extend_from_slice(payload);
    stream.write_all(&record)?;
    stream.flush()
}

fn read_json(stream: &mut TcpStream) -> io::Result<Json> {
    let mut header = [0u8; 12];
    stream.read_exact(&mut header)?;
    check_header(&header)?;
    let length = u32::from_le_bytes(header[8..12].try_into().unwrap()) as usize;
    let mut payload = vec![0u8; length];
    stream.read_exact(&mut payload)?;
    let text = std::str::from_utf8(&payload)
        .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))?;
    json::parse(text).map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))
}

fn take_record(buffer: &mut Vec<u8>) -> io::Result<Option<Json>> {
    if buffer.len() < 12 {
        return Ok(None);
    }
    check_header(&buffer[..12])?;
    let length = u32::from_le_bytes(buffer[8..12].try_into().unwrap()) as usize;
    if buffer.len() < 12 + length {
        return Ok(None);
    }
    let payload: Vec<u8> = buffer[12..12 + length].to_vec();
    buffer.drain(..12 + length);
    let text = std::str::from_utf8(&payload)
        .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))?;
    json::parse(text)
        .map(Some)
        .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))
}

fn check_header(header: &[u8]) -> io::Result<()> {
    if &header[0..4] != b"UKMC" || header[4] != 1 || header[5] != 0 || header[6] != 0 || header[7] != 0 {
        return Err(invalid("bad record header"));
    }
    let length = u32::from_le_bytes(header[8..12].try_into().unwrap()) as usize;
    if length < 2 || length > JSON_MAX {
        return Err(invalid("bad record length"));
    }
    Ok(())
}

fn invalid(message: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message)
}

fn escape(text: &str) -> String {
    text.replace('\\', "\\\\").replace('"', "\\\"")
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

fn effective_uid() -> io::Result<u32> {
    let status = fs::read_to_string("/proc/self/status")?;
    for line in status.lines() {
        if let Some(rest) = line.strip_prefix("Uid:") {
            if let Some(real) = rest.split_whitespace().next() {
                return real
                    .parse()
                    .map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error));
            }
        }
    }
    Err(io::Error::new(io::ErrorKind::NotFound, "no Uid line"))
}

fn random_hex() -> io::Result<String> {
    let mut bytes = [0u8; 16];
    File::open("/dev/urandom")?.read_exact(&mut bytes)?;
    let mut text = String::with_capacity(32);
    for byte in bytes {
        text.push_str(&format!("{byte:02x}"));
    }
    Ok(text)
}

const LOCK_EX: i32 = 2;
const LOCK_NB: i32 = 4;

unsafe extern "C" {
    fn flock(fd: i32, operation: i32) -> i32;
}

/// The JSON subset the protocol needs: compact objects, arrays, strings,
/// numbers, booleans and null. No duplicate-key rejection beyond the last
/// value winning, and no depth limit beyond the recursion of the parser.
mod json {
    #[derive(Clone, Debug)]
    pub enum Json {
        Null,
        Bool(bool),
        Num(f64),
        Str(String),
        Arr(Vec<Json>),
        Obj(Vec<(String, Json)>),
    }

    impl Json {
        pub fn get(&self, key: &str) -> Option<&Json> {
            match self {
                Json::Obj(fields) => fields.iter().find(|(name, _)| name == key).map(|(_, value)| value),
                _ => None,
            }
        }

        pub fn as_str(&self) -> Option<&str> {
            match self {
                Json::Str(text) => Some(text),
                _ => None,
            }
        }

        pub fn as_u64(&self) -> Option<u64> {
            match self {
                Json::Num(value) if *value >= 0.0 && value.fract() == 0.0 => Some(*value as u64),
                _ => None,
            }
        }

        pub fn render(&self) -> String {
            match self {
                Json::Null => "null".into(),
                Json::Bool(value) => value.to_string(),
                Json::Num(value) => {
                    if value.fract() == 0.0 {
                        format!("{value:.0}")
                    } else {
                        value.to_string()
                    }
                }
                Json::Str(text) => format!("\"{}\"", super::escape(text)),
                Json::Arr(items) => {
                    let parts: Vec<String> = items.iter().map(Json::render).collect();
                    format!("[{}]", parts.join(","))
                }
                Json::Obj(fields) => {
                    let parts: Vec<String> = fields
                        .iter()
                        .map(|(key, value)| format!("\"{}\":{}", super::escape(key), value.render()))
                        .collect();
                    format!("{{{}}}", parts.join(","))
                }
            }
        }
    }

    pub fn parse(text: &str) -> Result<Json, String> {
        let mut parser = Parser { bytes: text.as_bytes(), pos: 0 };
        let value = parser.value()?;
        parser.space();
        if parser.pos != parser.bytes.len() {
            return Err("trailing characters".into());
        }
        Ok(value)
    }

    struct Parser<'a> {
        bytes: &'a [u8],
        pos: usize,
    }

    impl Parser<'_> {
        fn peek(&self) -> Option<u8> {
            self.bytes.get(self.pos).copied()
        }

        fn space(&mut self) {
            while matches!(self.peek(), Some(b' ' | b'\t' | b'\r' | b'\n')) {
                self.pos += 1;
            }
        }

        fn value(&mut self) -> Result<Json, String> {
            self.space();
            match self.peek() {
                Some(b'{') => self.object(),
                Some(b'[') => self.array(),
                Some(b'"') => self.string().map(Json::Str),
                Some(b't') => {
                    self.literal("true")?;
                    Ok(Json::Bool(true))
                }
                Some(b'f') => {
                    self.literal("false")?;
                    Ok(Json::Bool(false))
                }
                Some(b'n') => {
                    self.literal("null")?;
                    Ok(Json::Null)
                }
                Some(_) => self.number(),
                None => Err("unexpected end".into()),
            }
        }

        fn object(&mut self) -> Result<Json, String> {
            self.pos += 1;
            let mut fields = Vec::new();
            self.space();
            if self.peek() == Some(b'}') {
                self.pos += 1;
                return Ok(Json::Obj(fields));
            }
            loop {
                self.space();
                let key = self.string()?;
                self.space();
                if self.peek() != Some(b':') {
                    return Err("expected colon".into());
                }
                self.pos += 1;
                let value = self.value()?;
                fields.push((key, value));
                self.space();
                match self.peek() {
                    Some(b',') => self.pos += 1,
                    Some(b'}') => {
                        self.pos += 1;
                        return Ok(Json::Obj(fields));
                    }
                    _ => return Err("expected comma or brace".into()),
                }
            }
        }

        fn array(&mut self) -> Result<Json, String> {
            self.pos += 1;
            let mut items = Vec::new();
            self.space();
            if self.peek() == Some(b']') {
                self.pos += 1;
                return Ok(Json::Arr(items));
            }
            loop {
                items.push(self.value()?);
                self.space();
                match self.peek() {
                    Some(b',') => self.pos += 1,
                    Some(b']') => {
                        self.pos += 1;
                        return Ok(Json::Arr(items));
                    }
                    _ => return Err("expected comma or bracket".into()),
                }
            }
        }

        fn string(&mut self) -> Result<String, String> {
            if self.peek() != Some(b'"') {
                return Err("expected string".into());
            }
            self.pos += 1;
            let mut text = String::new();
            loop {
                let byte = self.peek().ok_or("unterminated string")?;
                self.pos += 1;
                match byte {
                    b'"' => return Ok(text),
                    b'\\' => {
                        let escaped = self.peek().ok_or("unterminated escape")?;
                        self.pos += 1;
                        match escaped {
                            b'"' => text.push('"'),
                            b'\\' => text.push('\\'),
                            b'/' => text.push('/'),
                            b'b' => text.push('\u{8}'),
                            b'f' => text.push('\u{c}'),
                            b'n' => text.push('\n'),
                            b'r' => text.push('\r'),
                            b't' => text.push('\t'),
                            b'u' => {
                                let mut code = 0u32;
                                for _ in 0..4 {
                                    let digit = self.peek().ok_or("short unicode escape")?;
                                    self.pos += 1;
                                    code = code * 16
                                        + (digit as char).to_digit(16).ok_or("bad unicode escape")?;
                                }
                                text.push(char::from_u32(code).unwrap_or('\u{fffd}'));
                            }
                            _ => return Err("bad escape".into()),
                        }
                    }
                    _ => text.push(byte as char),
                }
            }
        }

        fn number(&mut self) -> Result<Json, String> {
            let start = self.pos;
            if self.peek() == Some(b'-') {
                self.pos += 1;
            }
            while matches!(self.peek(), Some(b'0'..=b'9' | b'.' | b'e' | b'E' | b'+' | b'-')) {
                self.pos += 1;
            }
            let text = std::str::from_utf8(&self.bytes[start..self.pos]).map_err(|_| "bad number")?;
            text.parse().map(Json::Num).map_err(|_| "bad number".into())
        }

        fn literal(&mut self, word: &str) -> Result<(), String> {
            if self.bytes[self.pos..].starts_with(word.as_bytes()) {
                self.pos += word.len();
                Ok(())
            } else {
                Err("bad literal".into())
            }
        }
    }
}
