"""
dpi_split.py — собственный обход DPI через разбиение TLS ClientHello.

Идея (с нуля, без внешних серверов)
-----------------------------------
Фильтр в сети читает SNI из TLS ClientHello, чтобы решить, резать соединение
или нет. Если ClientHello приходит двумя TCP-сегментами, и граница разреза
попадает внутрь поля SNI, DPI не видит полного имени — и пропускает поток.
TCP у сервера склеит данные обратно, поэтому TLS-хендшейк проходит нормально.

Модуль ничего не подменяет: соединение идёт к настоящему серверу,
сертификаты проверяются как обычно. Никаких внешних точек не нужно.

Механика
--------
  исходный пакет:   [IP][TCP][ 16 03 01 ... 00 00 <len> 00 <n> "www.youtube.com" ...]
  после модуля:
     сегмент 1:     [IP][TCP][ 16 03 01 ... 00 00 <len> 00 <n> "www.you" ]
     сегмент 2:     [IP][TCP][ "tube.com" ... ]          (seq += длина 1-го)

Запуск (нужны права администратора):
    python dpi_split.py
    python dpi_split.py --split-pos 130      # вручную
    python dpi_split.py --port 443,8443
"""
import argparse
import ctypes
import ctypes.wintypes as wt
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
try:
    import fake_hello
except ImportError:
    fake_hello = None
try:
    import fooling
except ImportError:
    fooling = None
import time

wd = ctypes.WinDLL("WinDivert.dll", use_last_error=True)

WINDIVERT_LAYER_NETWORK = 0
MASK = 0xFFFFFFFF


class WINDIVERT_ADDRESS(ctypes.Structure):
    _fields_ = [
        ("Timestamp", ctypes.c_int64),
        ("Layer", ctypes.c_uint8),
        ("Event", ctypes.c_uint8),
        ("Sniffed", ctypes.c_uint8),
        ("Outbound", ctypes.c_uint8),
        ("Loopback", ctypes.c_uint8),
        ("Impostor", ctypes.c_uint8),
        ("PseudoIPChecksum", ctypes.c_uint8),
        ("PseudoTCPChecksum", ctypes.c_uint8),
        ("PseudoUDPChecksum", ctypes.c_uint8),
        ("Reserved3", ctypes.c_uint8),
        ("Reserved2", ctypes.c_uint16),
        ("Union", ctypes.c_uint64),
    ]


wd.WinDivertOpen.restype = wt.HANDLE
wd.WinDivertOpen.argtypes = [wt.LPCSTR, wt.INT, ctypes.c_int16, ctypes.c_uint64]
wd.WinDivertRecv.restype = wt.BOOL
wd.WinDivertRecv.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.UINT,
                             ctypes.POINTER(wt.UINT), ctypes.POINTER(WINDIVERT_ADDRESS)]
wd.WinDivertSend.restype = wt.BOOL
wd.WinDivertSend.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.UINT,
                             ctypes.POINTER(wt.UINT), ctypes.POINTER(WINDIVERT_ADDRESS)]


def _csum(data: bytes) -> int:
    if len(data) % 2:
        data += b"\x00"
    s = sum(struct.unpack("!%dH" % (len(data) // 2), data))
    while s >> 16:
        s = (s & 0xFFFF) + (s >> 16)
    return (~s) & 0xFFFF


def _fix(pkt: bytearray, seq: int) -> bytes:
    """Ставит новый seq и пересчитывает IP/TCP контрольные суммы."""
    ihl = (pkt[0] & 0x0F) * 4
    struct.pack_into("!I", pkt, ihl + 4, seq & MASK)
    struct.pack_into("!H", pkt, 2, len(pkt))
    # IP checksum
    struct.pack_into("!H", pkt, 10, 0)
    struct.pack_into("!H", pkt, 10, _csum(bytes(pkt[:ihl])))
    # TCP checksum
    struct.pack_into("!H", pkt, ihl + 16, 0)
    pseudo = bytes(pkt[12:20]) + struct.pack("!BBH", 0, 6, len(pkt) - ihl)
    struct.pack_into("!H", pkt, ihl + 16, _csum(pseudo + bytes(pkt[ihl:])))
    return bytes(pkt)


def _sni_offset(payload: bytes):
    """Возвращает (смещение имени в SNI, имя) или (-1, ''), если это не ClientHello.

    Раскладка:  [5] record hdr | [9..] handshake | [43..] extensions
    extension server_name:  00 00 | len(2) | list_len(2) | 00 | name_len(2) | name
    """
    if len(payload) < 6 or payload[0] != 0x16 or payload[5] != 0x01:
        return -1, ""
    # обходим блок extensions, начиная после session_id / cipher_suites / compression
    try:
        p = 43
        sid_len = payload[p]
        p += 1 + sid_len
        cs_len = struct.unpack_from("!H", payload, p)[0]
        p += 2 + cs_len
        comp_len = payload[p]
        p += 1 + comp_len
        ext_total = struct.unpack_from("!H", payload, p)[0]
        p += 2
        end = min(len(payload), p + ext_total)
        while p + 4 <= end:
            ext_type = struct.unpack_from("!H", payload, p)[0]
            ext_len = struct.unpack_from("!H", payload, p + 2)[0]
            body = p + 4
            if ext_type == 0:                       # server_name
                name_len = struct.unpack_from("!H", payload, body + 3)[0]
                name_off = body + 5
                if name_off + name_len <= len(payload):
                    name = payload[name_off:name_off + name_len]
                    if all(32 < b < 127 or b == 46 for b in name):
                        return name_off, name.decode("ascii")
            p = body + ext_len
    except (IndexError, struct.error):
        pass
    # запасной путь: линейный поиск подходящей строки-домена
    i = payload.find(b".com")
    if 40 < i < len(payload):
        return i + 1, ""
    return -1, ""


def _split(pkt: bytes, pos: int, ovl: int = 0):
    """Режет пакет на два TCP-сегмента по границе pos внутри payload.

    ovl > 0 включает seqovl (sequence overlap): второй сегмент начинается
    на ovl байт РАНЬШЕ, то есть повторяет хвост первого сегмента.
    DPI видит два пересекающихся потока данных, сервер — корректную
    последовательность (перекрытие отбрасывается как дубль).

    Пример (pos=140, ovl=20):
        seg1: seq=1000, данные [0:140]
        seg2: seq=1120, данные [120:...]   <- 20 байт повторены
    """
    ihl = (pkt[0] & 0x0F) * 4
    tcp_off = ihl + ((pkt[ihl + 12] >> 4) * 4)
    total = struct.unpack("!H", pkt[2:4])[0]
    payload = pkt[tcp_off:total]
    if not (0 < pos < len(payload)):
        return None
    seq = struct.unpack("!I", pkt[ihl + 4:ihl + 8])[0]
    hdr = bytearray(pkt[:tcp_off])

    if ovl and ovl < pos:
        start2 = pos - ovl
        p1 = bytearray(hdr) + bytearray(payload[:pos])
        p2 = bytearray(hdr) + bytearray(payload[start2:])
        return _fix(p1, seq), _fix(p2, seq + start2)

    p1 = bytearray(hdr) + bytearray(payload[:pos])
    p2 = bytearray(hdr) + bytearray(payload[pos:])
    return _fix(p1, seq), _fix(p2, seq + pos)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", default="443")
    ap.add_argument("--split-pos", type=int, default=0, help="0 = в начале SNI")
    ap.add_argument("--seqovl", type=int, default=0,
                    help="перекрытие sequence numbers в байтах (0 = выключено)")
    ap.add_argument("--fake-sni", default="www.google.com",
                    help="SNI для фейкового hello (пусто = без фейка)")
    ap.add_argument("--no-fake", action="store_true", help="отключить фейковый hello")
    ap.add_argument("--no-split", action="store_true",
                    help="не разрезать настоящий hello (только фейк)")
    ap.add_argument("--fake-ttl", type=int, default=1,
                    help="TTL фейкового пакета (1 = умирает в сети)")
    ap.add_argument("--fooling", default="",
                    help="режимы порчи фейка: badsum,badseq,ts,ttl (пусто = нет)")
    ap.add_argument("--fake-gap", type=float, default=0,
                    help="пауза после фейка, мс (чтобы DPI увидел его первым)")
    ap.add_argument("--seg-gap", type=float, default=0,
                    help="пауза между сегментами настоящего hello, мс")
    ap.add_argument("--dry-run", type=int, default=0,
                    help="секунд работать без изменения трафика (только логи)")
    a = ap.parse_args()

    # Без 'outbound': WinDivert помечает часть пакетов direction=0,
    # поэтому направление проверяем сами по признаку payload.
    filt = "tcp and (tcp.DstPort == %s)" % a.port
    handle = wd.WinDivertOpen(filt.encode(), WINDIVERT_LAYER_NETWORK, 0, 0)
    if not handle or handle == ctypes.c_void_p(-1).value:
        sys.exit("WinDivertOpen failed (err=%d). Нужны права администратора."
                 % ctypes.get_last_error())
    print("[dpi_split] фильтр: %s" % filt)
    print("[dpi_split] разрез: %s | seqovl: %d" % (
        a.split_pos or "начало SNI (авто)", a.seqovl))
    if a.dry_run:
        print("[dpi_split] DRY-RUN %d c: трафик НЕ меняется" % a.dry_run)
    print("[dpi_split] работает. Ctrl+C — остановить.")

    buf = ctypes.create_string_buffer(65536)
    n = wt.UINT(0)
    split_n = dry_n = 0
    deadline = time.time() + a.dry_run if a.dry_run else None

    def passthrough():
        wd.WinDivertSend(handle, buf, n.value, ctypes.byref(n), ctypes.byref(addr))

    def send_fake(pkt, sni):
        """Шлёт фейковый ClientHello с подменённым SNI и малым TTL.

        Пакет уходит в сеть, но TTL=1 не даёт ему дойти до сервера.
        DPI видит его первым и помечает поток как разрешённый.
        """
        if not fake_hello or not a.fake_sni:
            return False
        # хвост настоящего пакета = TLS-запись ClientHello
        ihl = (pkt[0] & 0x0F) * 4
        tcp_off = ihl + ((pkt[ihl + 12] >> 4) * 4)
        total = struct.unpack("!H", pkt[2:4])[0]
        real_payload = pkt[tcp_off:total]
        if not real_payload or real_payload[0] != 0x16:
            return False
        # подменяем SNI в копии, сохраняя длину (иначе размеры не сойдутся)
        swapped, ok = fake_hello.replace_sni(real_payload, a.fake_sni)
        if not ok:
            # длины не совпали — собираем отдельный фейк из шаблона
            swapped = fake_hello.build_fake_hello(a.fake_sni)
        fake_pkt = bytearray(pkt[:tcp_off]) + bytearray(swapped)
        fake_pkt = fake_hello.patch_ip_ttl(bytes(fake_pkt), ttl=a.fake_ttl)
        fake_pkt = fake_hello.patch_ipid(fake_pkt, 0xBEEF)
        # буфер должен быть изменяемым и достаточной длины
        fake_buf = ctypes.create_string_buffer(bytes(fake_pkt), len(fake_pkt))
        fl = wt.UINT(len(fake_pkt))
        r = wd.WinDivertSend(handle, fake_buf, len(fake_pkt), ctypes.byref(fl),
                             ctypes.byref(addr))
        if not r:
            err = ctypes.get_last_error()
            sys.stderr.write("[dpi_split] fake send err=%d len=%d\n" % (err, len(fake_pkt)))
        return bool(r)

    while True:
        if deadline and time.time() > deadline:
            print("[dpi_split] dry-run завершён: разобрано hello=%d" % dry_n)
            return
        addr = WINDIVERT_ADDRESS()
        try:
            ok = wd.WinDivertRecv(handle, buf, 65536, ctypes.byref(n), ctypes.byref(addr))
        except KeyboardInterrupt:
            return
        if not ok:
            continue
        pkt = buf.raw[:n.value]
        if len(pkt) < 40:
            passthrough()
            continue
        ihl = (pkt[0] & 0x0F) * 4
        if ihl < 20 or ihl > len(pkt):
            passthrough()
            continue
        tcp_off = ihl + ((pkt[ihl + 12] >> 4) * 4)
        if tcp_off >= len(pkt):
            passthrough()
            continue
        total = struct.unpack("!H", pkt[2:4])[0]
        if total < tcp_off or total > len(pkt):
            passthrough()
            continue
        payload = pkt[tcp_off:total]
        off, sni = _sni_offset(payload)
        if off < 0:
            passthrough()
            continue

        dry_n += 1
        if a.no_split:
            # режим "только фейк": настоящий пакет уходит целиком
            faked = False
            if not a.no_fake:
                try:
                    faked = send_fake(pkt, sni)
                except Exception as e:
                    sys.stderr.write("[dpi_split] fake: %s\n" % e)
            passthrough()
            split_n += 1
            if split_n <= 15 or split_n % 100 == 0:
                print("[dpi_split] #%d SNI=%-28s fake=%s no-split" % (split_n, sni, faked))
            continue
        # разрез ровно в начале имени SNI: DPI видит заголовок без имени домена
        pos = a.split_pos or off
        inside = off <= pos < off + len(sni)
        parts = _split(pkt, pos, a.seqovl)
        if not parts or a.dry_run:
            if a.dry_run and dry_n <= 10:
                print("[dpi_split] DRY #%d SNI=%-28s name=[%d..%d] pos=%d payload=%d %s" % (
                    dry_n, sni, off, off + len(sni), pos, len(payload),
                    "внутри имени" if inside else "ВНЕ ИМЕНИ"))
            passthrough()
            continue

        # 0) испорченные копии (fooling): DPI их прочитает, стек отбросит
        n_fake_fool = 0
        if a.fooling and fooling:
            try:
                modes = [m.strip() for m in a.fooling.split(",") if m.strip()]
                # копия с подменённым SNI (если возможно) или настоящая
                src = pkt
                if fake_hello and a.fake_sni:
                    swapped, ok2 = fake_hello.replace_sni(payload, a.fake_sni)
                    if ok2:
                        src = pkt[:tcp_off] + swapped
                for f in fooling.make_fakes(bytes(src), modes, ttl=a.fake_ttl):
                    fb = ctypes.create_string_buffer(f, len(f))
                    fn = wt.UINT(len(f))
                    if wd.WinDivertSend(handle, fb, len(f), ctypes.byref(fn),
                                        ctypes.byref(addr)):
                        n_fake_fool += 1
                if n_fake_fool and a.fake_gap:
                    time.sleep(a.fake_gap / 1000.0)
            except Exception as e:
                sys.stderr.write("[dpi_split] fooling: %s\n" % e)

        # 1) фейк с разрешённым SNI: DPI пропускает, сервер не получает (TTL)
        faked = False
        if not a.no_fake:
            try:
                faked = send_fake(pkt, sni)
            except Exception as e:
                sys.stderr.write("[dpi_split] fake: %s\n" % e)

        # пауза, чтобы фейк дошёл до DPI раньше настоящего hello
        if faked and a.fake_gap:
            time.sleep(a.fake_gap / 1000.0)

        # 2) настоящий ClientHello двумя сегментами
        for i, seg in enumerate(parts):
            r = wd.WinDivertSend(handle, seg, len(seg), ctypes.byref(n), ctypes.byref(addr))
            if not r:
                sys.stderr.write("[dpi_split] send failed err=%d\n" % ctypes.get_last_error())
            if i == 0 and a.seg_gap:
                time.sleep(a.seg_gap / 1000.0)
        split_n += 1
        if split_n <= 15 or split_n % 100 == 0:
            print("[dpi_split] #%d SNI=%-28s name=[%d..%d] pos=%d payload=%d fake=%s" % (
                split_n, sni, off, off + len(sni), pos, len(payload), faked))


if __name__ == "__main__":
    main()
