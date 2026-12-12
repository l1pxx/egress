"""
raztray.py — иконка в области уведомлений Windows.

Сделано на чистом ctypes (WinAPI), без сторонних библиотек.
Умеет:
    Tray(callbacks)      — создать иконку
    tray.start()         — запустить в отдельном потоке
    tray.stop()          — убрать иконку
    tray.show_balloon()  — всплывающая подсказка

Меню по правому клику:
    Показать
    Включить / Выключить обход
    Выход
"""
import ctypes
import ctypes.wintypes as wt
import os
import threading
import time

user32 = ctypes.WinDLL("user32", use_last_error=True)
user32.DefWindowProcW.argtypes = [wt.HWND, wt.UINT, ctypes.c_size_t, ctypes.c_ssize_t]
user32.DefWindowProcW.restype = ctypes.c_ssize_t
gdi32 = ctypes.WinDLL("gdi32", use_last_error=True)
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

# ---- константы ----
WM_APP = 0x8000
WM_TRAYICON = WM_APP + 1
WM_LBUTTONUP = 0x0202
WM_RBUTTONUP = 0x0205
WM_COMMAND = 0x0111
WM_DESTROY = 0x0002
WM_CLOSE = 0x0010
WM_TIMER = 0x0113
WM_QUIT = 0x0012

NIM_ADD = 0
NIM_MODIFY = 1
NIM_DELETE = 2
NIF_MESSAGE = 0x01
NIF_ICON = 0x02
NIF_TIP = 0x04
NIF_INFO = 0x10

MF_STRING = 0x00000000
MF_SEPARATOR = 0x00000800
MF_CHECKED = 0x00000008
MF_GRAYED = 0x00000001
TPM_RIGHTBUTTON = 0x0002
TPM_LEFTALIGN = 0x0000

ID_SHOW = 1001
ID_TOGGLE = 1002
ID_EXIT = 1003


class NOTIFYICONDATA(ctypes.Structure):
    _fields_ = [
        ("cbSize", wt.DWORD),
        ("hWnd", wt.HWND),
        ("uID", wt.UINT),
        ("uFlags", wt.UINT),
        ("uCallbackMessage", wt.UINT),
        ("hIcon", wt.HICON),
        ("szTip", wt.WCHAR * 128),
        ("dwState", wt.DWORD),
        ("dwStateMask", wt.DWORD),
        ("szInfo", wt.WCHAR * 256),
        ("uVersion", wt.UINT),
        ("szInfoTitle", wt.WCHAR * 64),
        ("dwInfoFlags", wt.DWORD),
    ]


LRESULT = ctypes.c_ssize_t
WNDPROC = ctypes.WINFUNCTYPE(LRESULT, wt.HWND, wt.UINT, ctypes.c_size_t, ctypes.c_ssize_t)


class WNDCLASS(ctypes.Structure):
    _fields_ = [
        ("style", wt.UINT),
        ("lpfnWndProc", WNDPROC),
        ("cbClsExtra", ctypes.c_int),
        ("cbWndExtra", ctypes.c_int),
        ("hInstance", wt.HINSTANCE),
        ("hIcon", wt.HICON),
        ("hCursor", wt.HANDLE),
        ("hbrBackground", wt.HBRUSH),
        ("lpszMenuName", wt.LPCWSTR),
        ("lpszClassName", wt.LPCWSTR),
    ]


def _make_icon(active=False):
    """
    Рисует иконку программно: красный/зелёный квадрат с буквой R.
    Не требует файла и Pillow.
    """
    size = 32
    # создаём DIB-секцию для иконки
    hdc_screen = user32.GetDC(0)
    hdc = gdi32.CreateCompatibleDC(hdc_screen)

    bmp = gdi32.CreateCompatibleBitmap(hdc_screen, size, size)
    gdi32.SelectObject(hdc, bmp)

    # заливка цветом
    color = 0x0000A020 if active else 0x003030B0  # BGR
    brush = gdi32.CreateSolidBrush(color)
    rect = wt.RECT(0, 0, size, size)
    user32.FillRect(hdc, ctypes.byref(rect), brush)
    gdi32.DeleteObject(brush)

    # белая буква R
    gdi32.SetBkMode(hdc, 1)          # TRANSPARENT
    gdi32.SetTextColor(hdc, 0x00FFFFFF)
    font = gdi32.CreateFontW(22, 0, 0, 0, 700, 0, 0, 0, 0, 0, 0, 0, 0, "Segoe UI")
    gdi32.SelectObject(hdc, font)
    user32.DrawTextW(hdc, "R", -1, ctypes.byref(rect), 0x0001 | 0x0004 | 0x0020)
    gdi32.DeleteObject(font)

    # маска (непрозрачная)
    mask_bmp = gdi32.CreateCompatibleBitmap(hdc_screen, size, size)
    mask_dc = gdi32.CreateCompatibleDC(hdc_screen)
    gdi32.SelectObject(mask_dc, mask_bmp)
    mrect = wt.RECT(0, 0, size, size)
    mbrush = gdi32.CreateSolidBrush(0x00000000)
    user32.FillRect(mask_dc, ctypes.byref(mrect), mbrush)
    gdi32.DeleteObject(mbrush)

    class ICONINFO(ctypes.Structure):
        _fields_ = [("fIcon", wt.BOOL), ("xHotspot", wt.DWORD),
                    ("yHotspot", wt.DWORD), ("hbmMask", wt.HBITMAP),
                    ("hbmColor", wt.HBITMAP)]

    ii = ICONINFO()
    ii.fIcon = True
    ii.hbmMask = mask_bmp
    ii.hbmColor = bmp
    hicon = user32.CreateIconIndirect(ctypes.byref(ii))

    gdi32.DeleteObject(bmp)
    gdi32.DeleteObject(mask_bmp)
    gdi32.DeleteDC(mask_dc)
    gdi32.DeleteDC(hdc)
    user32.ReleaseDC(0, hdc_screen)
    return hicon, size, size


class Tray:
    """Иконка в трее с меню."""

    def __init__(self, title="RAZBLOCK", on_show=None, on_toggle=None,
                 on_exit=None, active=False):
        self.title = title
        self.on_show = on_show
        self.on_toggle = on_toggle
        self.on_exit = on_exit
        self.active = active
        self.hwnd = None
        self.hicon = None
        self._thread = None
        self._stop = False
        self._wndproc = None
        self._class_name = "RAZBLOCKTray_%d" % id(self)

    # ---------------- внутреннее ----------------
    def _wnd_proc(self, hwnd, msg, wparam, lparam):
        if msg == WM_TRAYICON:
            if lparam == WM_LBUTTONUP:
                if self.on_show:
                    self.on_show()
            elif lparam == WM_RBUTTONUP:
                self._show_menu()
            return 0
        elif msg == WM_COMMAND:
            cmd = wparam & 0xFFFF
            if cmd == ID_SHOW:
                if self.on_show:
                    self.on_show()
            elif cmd == ID_TOGGLE:
                if self.on_toggle:
                    self.on_toggle()
                self._refresh()
            elif cmd == ID_EXIT:
                if self.on_exit:
                    self.on_exit()
            return 0
        elif msg == WM_DESTROY:
            user32.PostQuitMessage(0)
            return 0
        return user32.DefWindowProcW(hwnd, msg, wparam, lparam)

    def _show_menu(self):
        hmenu = user32.CreatePopupMenu()
        user32.AppendMenuW(hmenu, MF_STRING, ID_SHOW, "Показать")
        user32.AppendMenuW(hmenu, MF_SEPARATOR, 0, None)
        label = "Выключить обход" if self.active else "Включить обход"
        flags = MF_STRING | (MF_CHECKED if self.active else 0)
        user32.AppendMenuW(hmenu, flags, ID_TOGGLE, label)
        user32.AppendMenuW(hmenu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(hmenu, MF_STRING, ID_EXIT, "Выход")

        pt = wt.POINT()
        user32.GetCursorPos(ctypes.byref(pt))
        user32.SetForegroundWindow(self.hwnd)
        user32.TrackPopupMenu(hmenu, TPM_RIGHTBUTTON | TPM_LEFTALIGN,
                              pt.x, pt.y, 0, self.hwnd, None)
        user32.PostMessageW(self.hwnd, 0, 0, 0)
        user32.DestroyMenu(hmenu)

    def _refresh(self):
        """Обновляет иконку и подсказку под текущее состояние."""
        if not self.hwnd:
            return
        old = self.hicon
        self.hicon, w, h = _make_icon(self.active)
        nid = self._nid()
        nid.uFlags = NIF_ICON | NIF_TIP
        nid.hIcon = self.hicon
        state = "работает" if self.active else "выключен"
        nid.szTip = "%s — %s" % (self.title, state)
        user32.Shell_NotifyIconW(NIM_MODIFY, ctypes.byref(nid))
        if old:
            user32.DestroyIcon(old)

    def _nid(self):
        nid = NOTIFYICONDATA()
        nid.cbSize = ctypes.sizeof(NOTIFYICONDATA)
        nid.hWnd = self.hwnd
        nid.uID = 1
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP
        nid.uCallbackMessage = WM_TRAYICON
        nid.hIcon = self.hicon
        state = "работает" if self.active else "выключен"
        nid.szTip = "%s — %s" % (self.title, state)
        return nid

    def _run(self):
        hinst = kernel32.GetModuleHandleW(None)

        self._wndproc = WNDPROC(self._wnd_proc)
        wc = WNDCLASS()
        wc.style = 0
        wc.lpfnWndProc = self._wndproc
        wc.hInstance = hinst
        wc.lpszClassName = self._class_name

        if not user32.RegisterClassW(ctypes.byref(wc)):
            err = ctypes.get_last_error()
            # класс мог быть зарегистрирован раньше
            if err not in (0, 1410):
                return

        self.hwnd = user32.CreateWindowExW(
            0, self._class_name, self.title, 0,
            0, 0, 0, 0, None, None, hinst, None)
        if not self.hwnd:
            return

        self.hicon, _, _ = _make_icon(self.active)
        nid = self._nid()
        if not user32.Shell_NotifyIconW(NIM_ADD, ctypes.byref(nid)):
            return

        msg = wt.MSG()
        while not self._stop:
            got = 0
            # не блокируемся навсегда — чтобы можно было остановить
            for _ in range(20):
                if user32.PeekMessageW(ctypes.byref(msg), None, 0, 0, 1):
                    if msg.message == WM_QUIT:
                        got = -1
                        break
                    user32.TranslateMessage(ctypes.byref(msg))
                    user32.DispatchMessageW(ctypes.byref(msg))
                    got = 1
                else:
                    break
            if got == -1:
                break
            time.sleep(0.05)

        user32.Shell_NotifyIconW(NIM_DELETE, ctypes.byref(nid))
        if self.hicon:
            user32.DestroyIcon(self.hicon)
            self.hicon = None
        if self.hwnd:
            user32.DestroyWindow(self.hwnd)
            self.hwnd = None

    # ---------------- наружное ----------------
    def start(self):
        if self._thread and self._thread.is_alive():
            return
        self._stop = False
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()
        time.sleep(0.35)          # даём иконке появиться

    def stop(self):
        self._stop = True
        if self.hwnd:
            try:
                user32.PostMessageW(self.hwnd, WM_CLOSE, 0, 0)
            except Exception:
                pass
        if self._thread:
            self._thread.join(timeout=2)

    def set_active(self, active):
        self.active = bool(active)
        self._refresh()

    def balloon(self, text, title="RAZBLOCK"):
        if not self.hwnd:
            return
        nid = self._nid()
        nid.uFlags = NIF_INFO
        nid.szInfo = text[:255]
        nid.szInfoTitle = title[:63]
        nid.dwInfoFlags = 0x00000001       # NIIF_INFO
        user32.Shell_NotifyIconW(NIM_MODIFY, ctypes.byref(nid))


# Shell_NotifyIconW — в shell32
_shell = ctypes.WinDLL("shell32", use_last_error=True)
user32.Shell_NotifyIconW = _shell.Shell_NotifyIconW
user32.Shell_NotifyIconW.argtypes = [wt.DWORD, ctypes.POINTER(NOTIFYICONDATA)]
user32.Shell_NotifyIconW.restype = wt.BOOL

