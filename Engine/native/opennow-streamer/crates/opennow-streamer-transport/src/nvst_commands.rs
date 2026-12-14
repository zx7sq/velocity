use super::{NvstStopCause, TransportError, UdpReceiverCommand};
use crate::nvst_input::motion_only;
use std::collections::VecDeque;
use std::sync::mpsc::TryRecvError;
use std::sync::{Arc, Mutex};

pub(super) const COMMAND_MESSAGES: usize = 256;
pub(super) const COMMAND_BYTES: usize = 64 * 1024;
pub(super) const COMMANDS_PER_ITERATION: usize = 32;

struct QueuedCommand {
    command: UdpReceiverCommand,
    bytes: usize,
    motion: bool,
}

#[derive(Default)]
struct Mailbox {
    #[cfg(windows)]
    waiting: Option<Arc<std::net::UdpSocket>>,
    pending: VecDeque<QueuedCommand>,
    bytes: usize,
    stop: Option<NvstStopCause>,
    closed: bool,
    dropped_motion: u64,
}

#[derive(Clone)]
pub(super) struct CommandSender(Arc<Mutex<Mailbox>>);

pub(super) struct CommandReceiver(Arc<Mutex<Mailbox>>);

pub(super) fn command_queue() -> (CommandSender, CommandReceiver) {
    let mailbox = Arc::new(Mutex::new(Mailbox::default()));
    (CommandSender(mailbox.clone()), CommandReceiver(mailbox))
}

impl Mailbox {
    fn notify(&mut self) {
        #[cfg(windows)]
        if let Some(signal) = self.waiting.take() {
            // Nonblocking, connected to itself on loopback. Never carries input data.
            let _ = signal.send(&[1]);
        }
    }

    fn stop(&mut self, cause: NvstStopCause) {
        self.notify();
        self.stop = Some(cause);
        self.closed = true;
        self.pending.clear();
        self.bytes = 0;
    }

    fn drop_motion(&mut self, command: UdpReceiverCommand) {
        if let UdpReceiverCommand::SendInput {
            reply: Some(reply), ..
        } = command
        {
            let _ = reply.send(Ok(()));
        }
        self.dropped_motion = self.dropped_motion.saturating_add(1);
        if self.dropped_motion % 1024 == 1 {
            opennow_streamer_protocol::log::log_async(
                "WARN",
                "nvst-input",
                &format!(
                    "admission dropped_motion={} pending_messages={} pending_bytes={}",
                    self.dropped_motion,
                    self.pending.len(),
                    self.bytes
                ),
            );
        }
    }
}

impl CommandSender {
    pub(super) fn send(&self, command: UdpReceiverCommand) -> Result<(), TransportError> {
        let bytes = match &command {
            UdpReceiverCommand::SendInput { bytes, .. } => bytes.len(),
            UdpReceiverCommand::SendText { text, .. } => text.as_str().len(),
            _ => 0,
        };
        let motion = bytes <= COMMAND_BYTES
            && matches!(&command,
                UdpReceiverCommand::SendInput { bytes, .. } if motion_only(bytes)
            );
        let mut mailbox = self
            .0
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        if mailbox.closed {
            return Err(TransportError::Closed);
        }
        if let UdpReceiverCommand::Stop(cause) = command {
            mailbox.stop(cause);
            return Ok(());
        }
        while mailbox.pending.len() >= COMMAND_MESSAGES
            || mailbox.bytes.saturating_add(bytes) > COMMAND_BYTES
        {
            if motion {
                mailbox.drop_motion(command);
                return Ok(());
            }
            if let Some(index) = mailbox.pending.iter().position(|queued| queued.motion) {
                let evicted = mailbox.pending.remove(index).expect("motion index");
                mailbox.bytes -= evicted.bytes;
                mailbox.drop_motion(evicted.command);
                continue;
            }
            if !matches!(command, UdpReceiverCommand::SendText { .. }) {
                mailbox.stop(NvstStopCause::InputDeliveryFailed);
            }
            return Err(TransportError::Closed);
        }
        mailbox.bytes += bytes;
        mailbox.pending.push_back(QueuedCommand {
            command,
            bytes,
            motion,
        });
        mailbox.notify();
        Ok(())
    }
}

impl CommandReceiver {
    #[cfg(windows)]
    pub(super) fn wait_for_packet(
        &self,
        network: &std::net::UdpSocket,
        signal: &Arc<std::net::UdpSocket>,
        wait: std::time::Duration,
    ) -> std::io::Result<bool> {
        use std::os::windows::io::AsRawSocket;
        use windows_sys::Win32::Networking::WinSock::{POLLRDNORM, WSAPOLLFD, WSAPoll};
        let poll_fd = |socket: &std::net::UdpSocket| WSAPOLLFD {
            fd: socket.as_raw_socket() as usize,
            events: POLLRDNORM,
            revents: 0,
        };
        let mut fds = [poll_fd(network), poll_fd(signal)];
        // Register and check under the same lock so a just-queued mouse report
        // can't miss the transition into the socket wait. Poll even with a
        // backlog so heavy input cannot starve incoming audio or video.
        let millis = {
            let mut mailbox = self
                .0
                .lock()
                .unwrap_or_else(std::sync::PoisonError::into_inner);
            if mailbox.closed || !mailbox.pending.is_empty() {
                0
            } else {
                mailbox.waiting = Some(Arc::clone(signal));
                wait.as_millis().clamp(1, i32::MAX as u128) as i32
            }
        };
        // SAFETY: both sockets stay alive throughout the call and fds holds two entries.
        let result = unsafe { WSAPoll(fds.as_mut_ptr(), 2, millis) };
        let error = (result < 0).then(std::io::Error::last_os_error);
        self.0
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .waiting = None;
        if let Some(error) = error {
            return Err(error);
        }
        if fds[1].revents != 0 {
            signal.recv(&mut [0])?;
        }
        Ok(fds[0].revents != 0)
    }

    pub(super) fn try_recv(&self) -> Result<UdpReceiverCommand, TryRecvError> {
        let mut mailbox = self
            .0
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        if let Some(cause) = mailbox.stop.take() {
            return Ok(UdpReceiverCommand::Stop(cause));
        }
        if let Some(queued) = mailbox.pending.pop_front() {
            mailbox.bytes -= queued.bytes;
            return Ok(queued.command);
        }
        if mailbox.closed || Arc::strong_count(&self.0) == 1 {
            Err(TryRecvError::Disconnected)
        } else {
            Err(TryRecvError::Empty)
        }
    }
}

#[cfg(windows)]
pub(super) fn input_signal() -> std::io::Result<Arc<std::net::UdpSocket>> {
    let signal = std::net::UdpSocket::bind((std::net::Ipv4Addr::LOCALHOST, 0))?;
    signal.connect(signal.local_addr()?)?;
    signal.set_nonblocking(true)?;
    Ok(Arc::new(signal))
}

impl Drop for CommandReceiver {
    fn drop(&mut self) {
        let mut mailbox = self
            .0
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        mailbox.closed = true;
        mailbox.pending.clear();
        mailbox.bytes = 0;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn input(input_type: u32, bytes: usize) -> UdpReceiverCommand {
        let mut packet = vec![0; bytes];
        packet[..4].copy_from_slice(&input_type.to_le_bytes());
        UdpReceiverCommand::SendInput {
            bytes: packet,
            reply: None,
        }
    }

    #[test]
    #[cfg(windows)]
    fn velocity_input_interrupts_socket_wait_and_preserves_network_readiness() {
        use std::time::{Duration, Instant};
        let network = std::net::UdpSocket::bind("127.0.0.1:0").unwrap();
        let signal = input_signal().unwrap();
        let (sender, receiver) = command_queue();
        let wait = Duration::from_secs(2);
        let worker = std::thread::spawn(move || {
            let start = Instant::now();
            while sender.0.lock().unwrap().waiting.is_none() {
                assert!(start.elapsed() < wait);
                std::thread::yield_now();
            }
            sender.send(input(7, 22)).unwrap();
            sender
        });
        let start = Instant::now();
        assert!(!receiver.wait_for_packet(&network, &signal, wait).unwrap());
        assert!(start.elapsed() < Duration::from_secs(1));
        let sender = worker.join().unwrap();
        assert!(receiver.try_recv().is_ok());
        sender.send(input(3, 18)).unwrap();
        assert!(!receiver.wait_for_packet(&network, &signal, wait).unwrap());
        network
            .send_to(&[42], network.local_addr().unwrap())
            .unwrap();
        assert!(receiver.wait_for_packet(&network, &signal, wait).unwrap());
        assert!(receiver.try_recv().is_ok());
        let mut buf = [0];
        network.recv_from(&mut buf).unwrap();
        assert_eq!(buf, [42]);
    }

    #[test]
    fn motion_fast_path_keeps_discrete_events() {
        for kind in 0_u32..=255 {
            let mut packet = [0; 22];
            packet[..4].copy_from_slice(&kind.to_le_bytes());
            assert_eq!(motion_only(&packet), matches!(kind, 5 | 7));
        }
        assert!(!motion_only(&[]));
        let mut bundle = vec![0x23, 0, 0, 0, 0, 0, 0, 0, 0, 0x22];
        bundle.extend_from_slice(&7_u32.to_le_bytes());
        bundle.extend_from_slice(&[0; 18]);
        assert!(motion_only(&bundle));
        bundle.push(0x22);
        bundle.extend_from_slice(&8_u32.to_le_bytes());
        bundle.extend_from_slice(&[0; 14]);
        assert!(!motion_only(&bundle));
    }

    #[test]
    #[cfg(windows)]
    #[ignore = "manual comparison of local command handoff on an idle socket"]
    fn velocity_measure_input_wait() {
        use std::time::{Duration, Instant};
        // Match the 1 ms timer resolution requested by the Windows renderer.
        #[link(name = "winmm")]
        unsafe extern "system" {
            fn timeBeginPeriod(period: u32) -> u32;
            fn timeEndPeriod(period: u32) -> u32;
        }
        struct Period;
        impl Drop for Period {
            fn drop(&mut self) {
                unsafe { timeEndPeriod(1); }
            }
        }
        assert_eq!(unsafe { timeBeginPeriod(1) }, 0);
        let _period = Period;
        let network = std::net::UdpSocket::bind("127.0.0.1:0").unwrap();
        let signal = input_signal().unwrap();
        let wait = Duration::from_millis(1);
        network.set_read_timeout(Some(wait)).unwrap();
        for wake in [false, true] {
            let (sender, receiver) = command_queue();
            let (tx, rx) = std::sync::mpsc::sync_channel::<()>(0);
            let worker = std::thread::spawn(move || {
                let mut times = Vec::new();
                for _ in 0..200 {
                    rx.recv().unwrap();
                    let start = Instant::now();
                    while start.elapsed() < Duration::from_micros(150) {
                        std::hint::spin_loop();
                    }
                    times.push(Instant::now());
                    sender.send(input(7, 22)).unwrap();
                }
                times
            });
            let mut ends = Vec::new();
            for _ in 0..200 {
                tx.send(()).unwrap();
                loop {
                    if receiver.try_recv().is_ok() {
                        break;
                    }
                    if wake {
                        receiver.wait_for_packet(&network, &signal, wait).unwrap();
                    } else {
                        let _ = network.recv_from(&mut [0]);
                    }
                }
                ends.push(Instant::now());
            }
            let mut delays: Vec<_> = ends
                .into_iter()
                .zip(worker.join().unwrap())
                .map(|(end, start)| end.duration_since(start).as_micros())
                .collect();
            delays.sort_unstable();
            println!(
                "wake={wake} median={} us p95={} us",
                delays[99], delays[189]
            );
        }
    }

    #[test]
    fn motion_pressure_is_bounded_and_discrete_releases_keep_fifo_order() {
        let (sender, receiver) = command_queue();
        sender.send(input(3, 18)).unwrap();
        for _ in 0..COMMAND_MESSAGES * 4 {
            sender.send(input(7, 22)).unwrap();
        }
        sender.send(input(4, 18)).unwrap();
        let mailbox = sender.0.lock().unwrap();
        assert_eq!(mailbox.pending.len(), COMMAND_MESSAGES);
        assert!(mailbox.bytes <= COMMAND_BYTES);
        assert!(mailbox.dropped_motion > 0);
        drop(mailbox);
        let mut discrete = Vec::new();
        while let Ok(UdpReceiverCommand::SendInput { bytes, .. }) = receiver.try_recv() {
            let kind = u32::from_le_bytes(bytes[..4].try_into().unwrap());
            if kind != 7 {
                discrete.push(kind);
            }
        }
        assert_eq!(discrete, [3, 4]);
        assert_eq!(sender.0.lock().unwrap().bytes, 0);
    }

    #[test]
    fn byte_pressure_settles_discrete_delivery_and_releases_text_reservation() {
        let (sender, receiver) = command_queue();
        let slot = opennow_streamer_protocol::text_input::TextInputSlot::default();
        sender
            .send(UdpReceiverCommand::SendText {
                text: slot.submit(&vec![b'x'; COMMAND_BYTES]).unwrap(),
                timestamp_us: 0,
            })
            .unwrap();
        assert_eq!(sender.0.lock().unwrap().bytes, COMMAND_BYTES);
        assert!(sender.send(input(4, 18)).is_err());
        assert!(matches!(
            receiver.try_recv(),
            Ok(UdpReceiverCommand::Stop(NvstStopCause::InputDeliveryFailed))
        ));
        assert!(slot.submit(b"new session").is_ok());
        assert!(sender.0.lock().unwrap().pending.is_empty());
    }

    #[test]
    fn rejected_paste_does_not_abort_discrete_input_and_drop_disconnects() {
        let (sender, receiver) = command_queue();
        for _ in 0..COMMAND_MESSAGES {
            sender.send(input(3, 18)).unwrap();
        }
        let slot = opennow_streamer_protocol::text_input::TextInputSlot::default();
        assert!(
            sender
                .send(UdpReceiverCommand::SendText {
                    text: slot.submit(b"paste").unwrap(),
                    timestamp_us: 0
                })
                .is_err()
        );
        assert!(!sender.0.lock().unwrap().closed);
        assert!(slot.submit(b"retry").is_ok());
        drop(sender);
        for _ in 0..COMMAND_MESSAGES {
            assert!(receiver.try_recv().is_ok());
        }
        assert!(matches!(
            receiver.try_recv(),
            Err(TryRecvError::Disconnected)
        ));
    }
}
