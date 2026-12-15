// SPDX-License-Identifier: MIT
//! Operating-system capability probe with no Horizon dependency.
//!
//! Each step prints one `OS_PROBE` line to stderr, which the game log keeps, and the
//! last line states whether the thread, the loopback socket and the child process
//! worked. A failure is printed as `FAIL` with its error, never swallowed.

use std::io::{Read, Write};
use std::net::{SocketAddr, TcpListener, TcpStream};
use std::process::Command;
use std::sync::mpsc;
use std::thread;
use std::time::{Duration, Instant};

/// Run every step once and print the result lines.
pub fn run() {
    eprintln!("OS_PROBE start pid={}", std::process::id());
    let child = probe_child();
    let (socket, worker) = probe_socket_and_thread();
    eprintln!(
        "OS_PROBE result thread={} socket={} child={}",
        state(worker),
        state(socket),
        state(child)
    );
}

fn state(worked: bool) -> &'static str {
    if worked { "ok" } else { "FAIL" }
}

fn probe_child() -> bool {
    match Command::new("/bin/echo")
        .arg("horizon-os-probe-child")
        .output()
    {
        Ok(output) => {
            let stdout = String::from_utf8_lossy(&output.stdout);
            eprintln!(
                "OS_PROBE child: /bin/echo exit={:?} stdout={:?}",
                output.status.code(),
                stdout.trim()
            );
            output.status.success() && stdout.trim() == "horizon-os-probe-child"
        }
        Err(error) => {
            eprintln!("OS_PROBE child: FAIL {error}");
            false
        }
    }
}

fn probe_socket_and_thread() -> (bool, bool) {
    let listener = match TcpListener::bind("127.0.0.1:0") {
        Ok(listener) => listener,
        Err(error) => {
            eprintln!("OS_PROBE socket: FAIL bind {error}");
            return (false, false);
        }
    };
    let address = match listener.local_addr() {
        Ok(address) => address,
        Err(error) => {
            eprintln!("OS_PROBE socket: FAIL local_addr {error}");
            return (false, false);
        }
    };
    eprintln!("OS_PROBE socket: listening on {address}");

    let (sender, receiver) = mpsc::channel();
    let worker = thread::Builder::new()
        .name("os-probe-worker".to_owned())
        .spawn(move || {
            eprintln!(
                "OS_PROBE thread: worker started name={:?}",
                thread::current().name()
            );
            let report = match accept_before(&listener, Instant::now() + Duration::from_secs(5)) {
                Ok((mut stream, peer)) => {
                    let mut request = [0u8; 4];
                    let read = stream.read(&mut request).unwrap_or(0);
                    let _ = stream.write_all(b"pong");
                    format!(
                        "accepted {peer} read {:?}",
                        String::from_utf8_lossy(&request[..read])
                    )
                }
                Err(error) => format!("FAIL accept {error}"),
            };
            let _ = sender.send(report);
        });
    let worker = match worker {
        Ok(worker) => worker,
        Err(error) => {
            eprintln!("OS_PROBE thread: FAIL spawn {error}");
            return (false, false);
        }
    };

    let socket = match TcpStream::connect(address) {
        Ok(mut stream) => {
            let sent = stream.write_all(b"ping").is_ok();
            let mut reply = [0u8; 4];
            let received = stream.read_exact(&mut reply).is_ok();
            eprintln!(
                "OS_PROBE socket: client sent={sent} received={received} reply={:?}",
                String::from_utf8_lossy(&reply)
            );
            sent && received && &reply == b"pong"
        }
        Err(error) => {
            eprintln!("OS_PROBE socket: FAIL connect {error}");
            false
        }
    };
    let report = receiver
        .recv()
        .unwrap_or_else(|error| format!("FAIL channel {error}"));
    eprintln!("OS_PROBE thread: worker reported {report}");
    let joined = worker.join().is_ok();
    (socket, joined && report.starts_with("accepted"))
}

/// Accept one connection, or fail at the deadline instead of blocking the game.
fn accept_before(
    listener: &TcpListener,
    deadline: Instant,
) -> std::io::Result<(TcpStream, SocketAddr)> {
    listener.set_nonblocking(true)?;
    loop {
        match listener.accept() {
            Ok(pair) => return Ok(pair),
            Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                if Instant::now() >= deadline {
                    return Err(error);
                }
                thread::sleep(Duration::from_millis(10));
            }
            Err(error) => return Err(error),
        }
    }
}
