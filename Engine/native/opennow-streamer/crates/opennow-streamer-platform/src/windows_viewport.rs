use windows_sys::Win32::{
    Foundation::{HWND, POINT, RECT},
    Graphics::Gdi::{ClientToScreen, GetMonitorInfoW, MONITORINFO, MonitorFromWindow, MONITOR_DEFAULTTONEAREST},
    UI::WindowsAndMessaging::{ClipCursor, GetClipCursor, GetClientRect, GetForegroundWindow,
        GetParent, GetWindowRect, IsIconic, IsWindowVisible, SetWindowPos, SWP_NOACTIVATE, SWP_NOZORDER},
};

type Bounds = [i32; 4];

fn edges(r: RECT) -> Bounds { [r.left,r.top,r.right,r.bottom] }

fn intersection(a: Bounds, b: Bounds) -> Option<Bounds> {
    let r = [a[0].max(b[0]), a[1].max(b[1]), a[2].min(b[2]), a[3].min(b[3])];
    (r[2]-r[0] >= 64 && r[3]-r[1] >= 64).then_some(r)
}

fn fit(w: i32, h: i32) -> Bounds {
    let width = w.min(h*16/9);
    let height = width*9/16;
    let x = (w-width)/2;
    let y = (h-height)/2;
    [x,y,x+width,y+height]
}

#[derive(Default)]
pub(crate) struct Viewport {
    pub(crate) unlocked: bool,
    owned: Option<Bounds>,
}

fn current_clip() -> Option<Bounds> {
    let mut rect = RECT::default();
    (unsafe { GetClipCursor(&mut rect) } != 0).then(|| edges(rect))
}

impl Viewport {
    pub(crate) fn release(&mut self) {
        // A newly focused application may already have installed its own clip.
        if let Some(previous) = self.owned.take() {
            if current_clip() == Some(previous) {
                unsafe { ClipCursor(std::ptr::null()); }
            }
        }
    }

    pub(crate) fn sync(&mut self, handle: isize, active: bool) {
        if !active { return self.release(); }
        let child = handle as HWND;
        unsafe {
            let parent = GetParent(child);
            let mut client = RECT::default();
            let mut origin = POINT::default();
            if parent.is_null() || IsIconic(parent) != 0 || IsWindowVisible(child) == 0
                || GetClientRect(parent, &mut client) == 0 || ClientToScreen(parent, &mut origin) == 0
                || client.right < 128 || client.bottom < 72 {
                return self.release();
            }
            // SDL can restore its initial size on a DPI or focus transition.
            // Use the actual host client area, including on negative-coordinate screens.
            let [x,y,right,bottom] = fit(client.right, client.bottom);
            let target = [origin.x+x,origin.y+y,origin.x+right,origin.y+bottom];
            let mut actual = RECT::default();
            if GetWindowRect(child,&mut actual) == 0 { return self.release(); }
            if edges(actual) != target && SetWindowPos(child,std::ptr::null_mut(),x,y,
                right-x,bottom-y,SWP_NOACTIVATE|SWP_NOZORDER) == 0 {
                return self.release();
            }
            if cfg!(test) || self.unlocked || GetForegroundWindow() != parent {
                return self.release();
            }
            let mut info = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
            if GetMonitorInfoW(MonitorFromWindow(parent,MONITOR_DEFAULTTONEAREST),&mut info) == 0 {
                return self.release();
            }
            let Some(bounds) = intersection(target,edges(info.rcMonitor)) else { return self.release(); };
            if self.owned == Some(bounds) && current_clip() == Some(bounds) { return; }
            let [left,top,right,bottom] = bounds;
            if GetForegroundWindow() == parent && ClipCursor(&RECT {left,top,right,bottom}) != 0 {
                self.owned = Some(bounds);
            } else {
                self.release();
            }
        }
    }
}

impl Drop for Viewport {
    fn drop(&mut self) { self.release(); }
}

#[test]
fn velocity_viewport_keeps_pointer_on_one_monitor() {
    assert_eq!(fit(1920,1080),[0,0,1920,1080]);
    assert_eq!(fit(2560,1080),[320,0,2240,1080]);
    assert_eq!(fit(1280,1024),[0,152,1280,872]);
    assert_eq!(intersection([-1600,10,320,1090],[-1920,0,0,1080]),Some([-1600,10,0,1080]));
    assert_eq!(intersection([0,0,1920,1080],[-1920,0,0,1080]),None);
}
