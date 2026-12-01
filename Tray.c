#ifndef UNICODE
#define UNICODE
#endif
#define _UNICODE
#include <windows.h>
#include <shellapi.h>
#include <strsafe.h>
#include <wchar.h>

enum { OPEN = 1, FOLDER, QUIT, TOGGLE, TRAY = WM_APP + 1, REQUEST = WM_APP + 2 };
static const wchar_t host_class[] = L"QuickPaper.Tray";
static HWND host;
static HANDLE worker;
static DWORD worker_pid;
static UINT explorer_ready;
static NOTIFYICONDATAW icon;

static BOOL CALLBACK find_panel(HWND window, LPARAM result) {
    DWORD pid;
    wchar_t title[32];
    GetWindowThreadProcessId(window, &pid);
    if (pid != worker_pid || !IsWindowVisible(window)) return TRUE;
    GetWindowTextW(window, title, ARRAYSIZE(title));
    if (wcscmp(title, L"QuickPaper") != 0) return TRUE;
    *(HWND *)result = window;
    return FALSE;
}

static void launch(UINT action) {
    if (worker && WaitForSingleObject(worker, 0) == WAIT_OBJECT_0) {
        CloseHandle(worker);
        worker = NULL;
    }
    if (worker) {
        HWND panel = NULL;
        EnumWindows(find_panel, (LPARAM)&panel);
        if (panel) {
            AllowSetForegroundWindow(worker_pid);
            if (action == TOGGLE) PostMessageW(panel, WM_CLOSE, 0, 0);
            else if (action == FOLDER) PostMessageW(panel, REQUEST, FOLDER, 0);
            else SetForegroundWindow(panel);
        }
        return;
    }
    wchar_t file[32768];
    DWORD size = GetModuleFileNameW(NULL, file, ARRAYSIZE(file));
    if (!size || size >= ARRAYSIZE(file)) return;
    wchar_t *base = wcsrchr(file, L'\\');
    if (!base || FAILED(StringCchCopyW(base + 1, ARRAYSIZE(file) - (base + 1 - file), L"QuickPaper.UI.exe"))) return;
    STARTUPINFOW startup = { .cb = sizeof(startup) };
    PROCESS_INFORMATION process;
    wchar_t command[96];
    StringCchCopyW(command, ARRAYSIZE(command), action == FOLDER ? L"QuickPaper.UI.exe --folder" : L"QuickPaper.UI.exe");
    if (!CreateProcessW(file, command, NULL, NULL, FALSE, 0, NULL, NULL, &startup, &process)) {
        MessageBoxW(NULL, L"Не удалось открыть QuickPaper.UI.exe. Переустановите QuickPaper.", L"QuickPaper", MB_ICONERROR);
        return;
    }
    CloseHandle(process.hThread);
    worker = process.hProcess;
    worker_pid = process.dwProcessId;
    AllowSetForegroundWindow(worker_pid);
}

static void menu(void) {
    HMENU popup = CreatePopupMenu();
    if (!popup) return;
    AppendMenuW(popup, MF_STRING, OPEN, L"Открыть обои");
    AppendMenuW(popup, MF_STRING, FOLDER, L"Выбрать папку…");
    AppendMenuW(popup, MF_SEPARATOR, 0, NULL);
    AppendMenuW(popup, MF_STRING, QUIT, L"Выход");
    POINT point;
    GetCursorPos(&point);
    SetForegroundWindow(host);
    UINT item = TrackPopupMenu(popup, TPM_RETURNCMD | TPM_RIGHTBUTTON, point.x, point.y, 0, host, NULL);
    DestroyMenu(popup);
    if (item == QUIT) DestroyWindow(host);
    else if (item) launch(item);
}

static LRESULT CALLBACK receive(HWND w, UINT msg, WPARAM wp, LPARAM lp) {
    if (explorer_ready && msg == explorer_ready) {
        Shell_NotifyIconW(NIM_ADD, &icon);
        return 0;
    }
    switch (msg) {
        case WM_HOTKEY: launch(TOGGLE); return 0;
        case REQUEST: launch(OPEN); return 0;
        case TRAY:
            if (lp == WM_LBUTTONUP) launch(OPEN);
            else if (lp == WM_RBUTTONUP) menu();
            return 0;
        case WM_DESTROY:
            Shell_NotifyIconW(NIM_DELETE, &icon);
            UnregisterHotKey(w, 1);
            PostQuitMessage(0);
            return 0;
    }
    return DefWindowProcW(w, msg, wp, lp);
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR args, int show) {
    (void)previous; (void)show; (void)args;
    int argc = 0;
    wchar_t **argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    BOOL tray_only = argv && argc > 1 && wcscmp(argv[1], L"--tray") == 0;
    if (argv) LocalFree(argv);
    HANDLE singleton = CreateMutexW(NULL, FALSE, L"Local\\QuickPaper.TrayHost");
    if (!singleton) return 1;
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
        for (int i = 0; i < 20; ++i) {
            HWND existing = FindWindowW(host_class, NULL);
            if (existing) {
                DWORD pid;
                GetWindowThreadProcessId(existing, &pid);
                AllowSetForegroundWindow(pid);
                if (!tray_only) PostMessageW(existing, REQUEST, 0, 0);
                break;
            }
            Sleep(25);
        }
        CloseHandle(singleton);
        return 0;
    }
    WNDCLASSW cls = { .lpfnWndProc = receive, .hInstance = instance, .lpszClassName = host_class };
    if (!RegisterClassW(&cls)) return 1;
    host = CreateWindowExW(WS_EX_TOOLWINDOW, host_class, L"QuickPaper.Tray", WS_POPUP,
        0, 0, 0, 0, NULL, NULL, instance, NULL);
    if (!host) return 1;
    explorer_ready = RegisterWindowMessageW(L"TaskbarCreated");
    BOOL hotkey = RegisterHotKey(host, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_F8);
    icon.cbSize = sizeof(icon);
    icon.hWnd = host;
    icon.uID = 1;
    icon.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    icon.uCallbackMessage = TRAY;
    icon.hIcon = LoadIconW(NULL, IDI_APPLICATION);
    StringCchCopyW(icon.szTip, ARRAYSIZE(icon.szTip), L"QuickPaper (Ctrl+Alt+F8)");
    Shell_NotifyIconW(NIM_ADD, &icon);
    if (!hotkey) {
        icon.uFlags |= NIF_INFO;
        StringCchCopyW(icon.szInfoTitle, ARRAYSIZE(icon.szInfoTitle), L"QuickPaper");
        StringCchCopyW(icon.szInfo, ARRAYSIZE(icon.szInfo), L"Ctrl+Alt+F8 занято. Откройте панель значком в трее.");
        Shell_NotifyIconW(NIM_MODIFY, &icon);
        icon.uFlags &= ~NIF_INFO;
    }
    if (!tray_only) launch(OPEN);
    MSG message;
    while (GetMessageW(&message, NULL, 0, 0) > 0) {
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    if (worker) CloseHandle(worker);
    CloseHandle(singleton);
    return 0;
}


