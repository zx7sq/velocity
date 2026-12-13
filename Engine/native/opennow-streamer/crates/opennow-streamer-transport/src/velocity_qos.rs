//! Session-scoped Windows qWAVE classification. No bandwidth reservation or machine policy.
use std::{io, net::{SocketAddr, UdpSocket}, os::windows::io::AsRawSocket};
use windows_sys::Win32::{Foundation::HANDLE, NetworkManagement::QoS::{
    QOSAddSocketToFlow, QOSCloseHandle, QOSCreateHandle, QOSRemoveSocketFromFlow,
    QOSTrafficTypeAudioVideo, QOS_NON_ADAPTIVE_FLOW, QOS_VERSION,
}};

pub(crate) struct Flow<'a> {
    handle: HANDLE,
    socket: &'a UdpSocket,
    id: u32,
}

impl Drop for Flow<'_> {
    fn drop(&mut self) {
        unsafe {
            if self.id != 0 {
                QOSRemoveSocketFromFlow(self.handle,self.socket.as_raw_socket() as usize,self.id,0);
            }
            QOSCloseHandle(self.handle);
        }
    }
}

fn classify(socket: &UdpSocket, peer: SocketAddr) -> io::Result<Flow<'_>> {
    let version = QOS_VERSION { MajorVersion:1, MinorVersion:0 };
    let mut handle = std::ptr::null_mut();
    let dest = socket2::SockAddr::from(peer);
    unsafe {
        if QOSCreateHandle(&version,&mut handle) == 0 { return Err(io::Error::last_os_error()); }
        let mut flow = Flow {handle,socket,id:0};
        if QOSAddSocketToFlow(handle, socket.as_raw_socket() as usize, dest.as_ptr().cast(),
            QOSTrafficTypeAudioVideo,QOS_NON_ADAPTIVE_FLOW,&mut flow.id) == 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(flow)
    }
}

pub(crate) fn request<'a>(socket: &'a UdpSocket, peer: SocketAddr, kind: &str) -> Option<Flow<'a>> {
    let dir = std::env::var_os("VELOCITY_QOS_DIR")?;
    let result = classify(socket,peer);
    let status = match &result {
        Ok(_) => "accepted".to_owned(),
        Err(e) => format!("unavailable ({})",e.raw_os_error().unwrap_or(0)),
    };
    let _ = std::fs::write(std::path::PathBuf::from(dir).join(kind),status);
    result.ok()
}

#[test]
fn velocity_qos_socket_survives_release_or_rejection() {
    let socket = UdpSocket::bind("127.0.0.1:0").unwrap();
    let destination = socket.local_addr().unwrap();
    let flow = classify(&socket,destination);
    match &flow {
        Ok(_) => println!("Windows accepted the local flow"),
        Err(error) => println!("Windows declined loopback priority: {error}"),
    }
    drop(flow);
    assert_eq!(socket.local_addr().unwrap(),destination);
}
