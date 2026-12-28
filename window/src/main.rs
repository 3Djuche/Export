#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

// The Export window talks to the SolidWorks add-in over stdin/stdout, one JSON message per line.
// It stays open between actions: requests go out with `send_to_host`, and the add-in's replies (and the
// progress it reports while exporting) are picked up by the page through `next_message`.

use serde_json::Value;
use std::io::{self, BufRead, Write};
use std::path::PathBuf;
use std::sync::{mpsc, Arc, Mutex};
use tauri::{Manager, PhysicalPosition, PhysicalSize, RunEvent, State, WindowEvent};

struct Inbox(Arc<Mutex<mpsc::Receiver<Value>>>);

/// Where the window was, and how big, the last time it was neither minimized nor maximized, and whether it was
/// maximized. Saved when the window closes and put back when it opens.
#[derive(Clone, Copy)]
struct Placement {
    x: i32,
    y: i32,
    width: u32,
    height: u32,
    maximized: bool,
}

struct LastPlacement(Mutex<Option<Placement>>);

fn placement_file() -> Option<PathBuf> {
    std::env::var_os("LOCALAPPDATA").map(|folder| PathBuf::from(folder).join("RRay").join("Export").join("window.json"))
}

fn legacy_placement_file() -> Option<PathBuf> {
    std::env::var_os("LOCALAPPDATA").map(|folder| PathBuf::from(folder).join("AutoExport").join("window.json"))
}

fn load_placement() -> Option<Placement> {
    let text = std::fs::read_to_string(placement_file()?)
        .or_else(|_| legacy_placement_file().ok_or_else(|| io::Error::from(io::ErrorKind::NotFound)).and_then(std::fs::read_to_string))
        .ok()?;
    let value: Value = serde_json::from_str(&text).ok()?;
    let number = |name: &str| value.get(name).and_then(Value::as_i64);
    let width = number("width")?;
    let height = number("height")?;
    if width < 200 || height < 150 || width > 20000 || height > 20000 {
        return None;
    }
    Some(Placement {
        x: number("x")? as i32,
        y: number("y")? as i32,
        width: width as u32,
        height: height as u32,
        maximized: value.get("maximized").and_then(Value::as_bool).unwrap_or(false),
    })
}

fn save_placement(placement: Option<Placement>) {
    let (Some(placement), Some(file)) = (placement, placement_file()) else { return };
    if let Some(folder) = file.parent() {
        let _ = std::fs::create_dir_all(folder);
    }
    let value = serde_json::json!({
        "x": placement.x, "y": placement.y, "width": placement.width, "height": placement.height, "maximized": placement.maximized
    });
    let _ = std::fs::write(file, value.to_string());
}

/// Notes where the window is after it moves or is resized. A minimized window keeps its last place; a maximized one
/// keeps its last normal size and place, and is marked maximized.
fn note_placement<R: tauri::Runtime>(window: &tauri::Window<R>) {
    let state = window.state::<LastPlacement>();
    let Ok(mut last) = state.0.lock() else { return };
    if window.is_minimized().unwrap_or(false) {
        return;
    }
    if window.is_maximized().unwrap_or(false) {
        if let Some(placement) = last.as_mut() {
            placement.maximized = true;
        }
        return;
    }
    if let (Ok(position), Ok(size)) = (window.outer_position(), window.inner_size()) {
        *last = Some(Placement { x: position.x, y: position.y, width: size.width, height: size.height, maximized: false });
    }
}

fn save_last<R: tauri::Runtime, M: Manager<R>>(manager: &M) {
    let state = manager.state::<LastPlacement>();
    let last = state.0.lock().ok().and_then(|last| *last);
    save_placement(last);
}

/// Whether the window's title bar would be on one of the screens, so a window last seen on a monitor that's gone
/// doesn't open out of reach.
fn on_screen<R: tauri::Runtime>(window: &tauri::WebviewWindow<R>, placement: &Placement) -> bool {
    let (x, y) = (placement.x + 60, placement.y + 12);
    window.available_monitors().map_or(false, |monitors| {
        monitors.iter().any(|monitor| {
            let (position, size) = (monitor.position(), monitor.size());
            x >= position.x && y >= position.y && x < position.x + size.width as i32 && y < position.y + size.height as i32
        })
    })
}

// The window isn't made an owned window of SolidWorks: an owner in another process ties the two programs' input and
// focus together, which can keep SolidWorks from activating documents during exports (flat-pattern DXF export failed
// while it was owned). "Keep this window on top" uses the window's own always-on-top instead.
#[tauri::command]
fn set_on_top(window: tauri::WebviewWindow, on: bool) {
    let _ = window.set_always_on_top(on);
}

#[tauri::command]
fn read_settings(input: State<'_, Value>) -> Value {
    input.inner().clone()
}

#[tauri::command]
fn send_to_host(message: Value) -> Result<(), String> {
    let mut output = io::stdout().lock();
    serde_json::to_writer(&mut output, &message).map_err(|error| error.to_string())?;
    writeln!(output).map_err(|error| error.to_string())?;
    output.flush().map_err(|error| error.to_string())
}

/// Waits for the add-in's next message. Returns null once SolidWorks has gone away.
#[tauri::command]
async fn next_message(inbox: State<'_, Inbox>) -> Result<Option<Value>, String> {
    let receiver = inbox.0.clone();
    tauri::async_runtime::spawn_blocking(move || {
        receiver
            .lock()
            .map(|messages| messages.recv().ok())
            .map_err(|error| error.to_string())
    })
    .await
    .map_err(|error| error.to_string())?
}

#[tauri::command]
fn cancel(app: tauri::AppHandle) {
    save_last(&app);
    app.exit(0);
}

/// The taskbar draws the window's icon. Tauri sets it from a single picture (32 px), which Windows stretches and
/// blurs at 150% and 200% scaling. Loaded from the program's own icon (icon.ico, which tauri-build puts in the
/// .exe as resource 32512), Windows can take the size drawn for the taskbar's size instead, as other programs do.
#[cfg(windows)]
fn use_resource_icon(window: &tauri::WebviewWindow) {
    use std::ffi::c_void;
    #[link(name = "user32")]
    extern "system" {
        fn LoadImageW(instance: *mut c_void, name: *const u16, kind: u32, cx: i32, cy: i32, flags: u32) -> *mut c_void;
        fn SendMessageW(window: *mut c_void, message: u32, wparam: usize, lparam: isize) -> isize;
        fn GetDpiForWindow(window: *mut c_void) -> u32;
        fn GetSystemMetricsForDpi(index: i32, dpi: u32) -> i32;
    }
    #[link(name = "kernel32")]
    extern "system" {
        fn GetModuleHandleW(name: *const u16) -> *mut c_void;
    }
    const IMAGE_ICON: u32 = 1;
    const LR_DEFAULTSIZE: u32 = 0x40;
    const LR_SHARED: u32 = 0x8000;
    const WM_SETICON: u32 = 0x80;
    const ICON_SMALL: usize = 0;
    const ICON_BIG: usize = 1;
    const SM_CXSMICON: i32 = 49;
    const APP_ICON: usize = 32512;

    let Ok(hwnd) = window.hwnd() else { return };
    let hwnd = hwnd.0 as *mut c_void;
    unsafe {
        let module = GetModuleHandleW(std::ptr::null());
        let big = LoadImageW(module, APP_ICON as *const u16, IMAGE_ICON, 0, 0, LR_DEFAULTSIZE | LR_SHARED);
        let small_size = GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForWindow(hwnd).max(96));
        let small = LoadImageW(module, APP_ICON as *const u16, IMAGE_ICON, small_size, small_size, 0);
        if !big.is_null() {
            SendMessageW(hwnd, WM_SETICON, ICON_BIG, big as isize);
        }
        if !small.is_null() {
            SendMessageW(hwnd, WM_SETICON, ICON_SMALL, small as isize);
        }
    }
}

fn main() {
    if let Err(error) = run() {
        eprintln!("{error}");
        std::process::exit(1);
    }
}

fn run() -> Result<(), String> {
    let mut json = String::new();
    io::stdin()
        .lock()
        .read_line(&mut json)
        .map_err(|error| format!("Could not read the document data from SolidWorks: {error}"))?;
    if json.trim().is_empty() {
        return Err("No data was received. Start this window from Tools > RRay Tools > Export in SolidWorks.".into());
    }
    let input: Value = serde_json::from_str(&json)
        .map_err(|error| format!("The data from SolidWorks could not be read: {error}"))?;

    // Every later line from the add-in is a reply or a pushed update. When the pipe closes, the sender is
    // dropped and `next_message` returns null, which tells the page to close.
    let (sender, receiver) = mpsc::channel();
    std::thread::spawn(move || {
        for line in io::stdin().lock().lines() {
            let Ok(line) = line else { break };
            if line.trim().is_empty() {
                continue;
            }
            if let Ok(message) = serde_json::from_str::<Value>(&line) {
                if sender.send(message).is_err() {
                    break;
                }
            }
        }
    });

    let on_top = input.pointer("/settings/KeepOnTop").and_then(Value::as_bool).unwrap_or(true);
    let app = tauri::Builder::default()
        .manage(input)
        .manage(Inbox(Arc::new(Mutex::new(receiver))))
        .manage(LastPlacement(Mutex::new(None)))
        .invoke_handler(tauri::generate_handler![read_settings, send_to_host, next_message, cancel, set_on_top])
        .setup(move |app| {
            // The window starts hidden (tauri.conf.json), is put where it was last time, and then shown.
            if let Some(window) = app.get_webview_window("main") {
                if let Some(placement) = load_placement() {
                    if on_screen(&window, &placement) {
                        let _ = window.set_size(PhysicalSize::new(placement.width, placement.height));
                        let _ = window.set_position(PhysicalPosition::new(placement.x, placement.y));
                        if let Ok(mut last) = app.state::<LastPlacement>().0.lock() {
                            *last = Some(placement);
                        }
                    }
                    if placement.maximized {
                        let _ = window.maximize();
                    }
                }
                #[cfg(windows)]
                use_resource_icon(&window);
                let _ = window.set_always_on_top(on_top);
                let _ = window.show();
                let _ = window.set_focus();
            }
            Ok(())
        })
        .on_window_event(|window, event| match event {
            WindowEvent::Moved(_) | WindowEvent::Resized(_) => note_placement(window),
            WindowEvent::CloseRequested { .. } => save_last(window),
            _ => {}
        })
        .build(tauri::generate_context!())
        .map_err(|error| format!("The Export window could not open: {error}"))?;
    app.run(|handle, event| {
        if let RunEvent::Exit = event {
            save_last(handle);
        }
    });
    Ok(())
}
