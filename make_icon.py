"""
Создаёт иконку EGRESS.ico — красный квадрат с белой буквой E.

Рисует через GDI (без Pillow), сохраняет в формате ICO.
Размеры: 16, 32, 48, 64, 128, 256.
"""
import ctypes
import ctypes.wintypes as wt
import os
import struct

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32
user32.GetDC.restype = ctypes.c_void_p
gdi32.CreateCompatibleDC.restype = ctypes.c_void_p
gdi32.CreateCompatibleBitmap.restype = ctypes.c_void_p
gdi32.CreateSolidBrush.restype = ctypes.c_void_p
gdi32.CreateFontW.restype = ctypes.c_void_p
gdi32.SelectObject.restype = ctypes.c_void_p

# типы аргументов (иначе OverflowError на 64-bit)
gdi32.SelectObject.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
gdi32.CreateCompatibleDC.argtypes = [ctypes.c_void_p]
gdi32.CreateCompatibleBitmap.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_int]
gdi32.CreateSolidBrush.argtypes = [ctypes.c_uint32]
gdi32.CreateFontW.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
    ctypes.c_int, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32,
    ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_wchar_p]
gdi32.DeleteObject.argtypes = [ctypes.c_void_p]
gdi32.DeleteDC.argtypes = [ctypes.c_void_p]
gdi32.GetDIBits.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint,
    ctypes.c_uint, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint]
gdi32.SetBkMode.argtypes = [ctypes.c_void_p, ctypes.c_int]
gdi32.SetTextColor.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
user32.FillRect.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p]
user32.DrawTextW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_int,
    ctypes.c_void_p, ctypes.c_uint]
user32.GetDC.argtypes = [ctypes.c_void_p]
user32.ReleaseDC.argtypes = [ctypes.c_void_p, ctypes.c_void_p]

SIZES = [16, 32, 48, 64, 128, 256]
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "EGRESS.ico")

# красный из интерфейса: #e23b3b  (BGR для COLORREF)
RED = 0x003B3BE2


def make_bitmap_rgba(size):
    """Рисует квадрат с буквой, возвращает RGBA-байты (снизу вверх)."""
    hdc_screen = user32.GetDC(0)
    hdc = gdi32.CreateCompatibleDC(hdc_screen)
    bmp = gdi32.CreateCompatibleBitmap(hdc_screen, size, size)
    gdi32.SelectObject(hdc, bmp)

    # фон
    brush = gdi32.CreateSolidBrush(RED)
    rect = wt.RECT(0, 0, size, size)
    user32.FillRect(hdc, ctypes.byref(rect), brush)
    gdi32.DeleteObject(brush)

    # буква E
    gdi32.SetBkMode(hdc, 1)
    gdi32.SetTextColor(hdc, 0x00FFFFFF)
    fh = int(size * 0.68)
    font = gdi32.CreateFontW(fh, 0, 0, 0, 700, 0, 0, 0, 0, 0, 0, 0, 0, "Segoe UI")
    gdi32.SelectObject(hdc, font)
    user32.DrawTextW(hdc, "E", -1, ctypes.byref(rect), 0x0001 | 0x0004 | 0x0020)
    gdi32.DeleteObject(font)

    # читаем пиксели (BGRA, снизу вверх)
    class BITMAPINFOHEADER(ctypes.Structure):
        _fields_ = [
            ("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
            ("biPlanes", wt.WORD), ("biBitCount", wt.WORD),
            ("biCompression", wt.DWORD), ("biSizeImage", wt.DWORD),
            ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
            ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD),
        ]

    bi = BITMAPINFOHEADER()
    bi.biSize = ctypes.sizeof(BITMAPINFOHEADER)
    bi.biWidth = size
    bi.biHeight = -size          # сверху вниз
    bi.biPlanes = 1
    bi.biBitCount = 32
    bi.biCompression = 0

    buf = ctypes.create_string_buffer(size * size * 4)
    gdi32.GetDIBits(hdc, bmp, 0, size, buf, ctypes.byref(bi), 0)

    data = bytearray(buf.raw)

    # добавляем альфу: всё непрозрачное
    rgba = bytearray(size * size * 4)
    for i in range(size * size):
        b, g, r = data[i * 4], data[i * 4 + 1], data[i * 4 + 2]
        rgba[i * 4] = r
        rgba[i * 4 + 1] = g
        rgba[i * 4 + 2] = b
        rgba[i * 4 + 3] = 255

    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(hdc)
    user32.ReleaseDC(0, hdc_screen)
    return bytes(rgba)


def make_ico():
    images = []
    for s in SIZES:
        rgba = make_bitmap_rgba(s)
        # BMP внутри ICO: заголовок + пиксели в BGRA
        hdr = struct.pack("<IiiHHIIiiII",
                          40, s, s * 2, 1, 32, 0, s * s * 4, 0, 0, 0, 0)
        # переворачиваем (ICO хранит снизу вверх)
        px = bytearray()
        for y in range(s - 1, -1, -1):
            row = rgba[y * s * 4:(y + 1) * s * 4]
            for x in range(s):
                r, g, b, a = row[x * 4:x * 4 + 4]
                px += bytes((b, g, r, a))
        # маска (все нули — используем альфу)
        mask_row = ((s + 31) // 32) * 4
        mask = b"\x00" * (mask_row * s)
        images.append((s, hdr + bytes(px) + mask))

    # собираем ICO
    n = len(images)
    offset = 6 + 16 * n
    entries = b""
    data = b""
    for s, img in images:
        w = 0 if s >= 256 else s
        h = 0 if s >= 256 else s
        entries += struct.pack("<BBBBHHII", w, h, 0, 0, 1, 32, len(img), offset)
        offset += len(img)
        data += img

    ico = struct.pack("<HHH", 0, 1, n) + entries + data
    with open(OUT, "wb") as f:
        f.write(ico)
    print("создано: %s (%d байт)" % (OUT, len(ico)))


if __name__ == "__main__":
    make_ico()
