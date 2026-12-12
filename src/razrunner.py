"""
runner.py — применение профиля движка к трафику.

Связывает:
  engine (списки + профиль)  +  chrome_hello (сборка фейка)  +  WinDivert

Порядок обработки одного ClientHello:
  1. определить SNI и адрес назначения
  2. проверить списки: обрабатывать ли (hosts/ipset + исключения)
  3. отправить фейк с разрешённым SNI (TTL для фейка из профиля)
  4. отправить настоящий ClientHello с учётом:
       - ip_id (подмена IP identification)
       - seqovl (перекрытие sequence)
       - split (разбиение)
       - fooling (испорченные копии)

Запуск (права администратора):
    python dpi-bypass\src\runner.py --profile youtube
    python dpi-bypass\src\runner.py --dry-run 10
"""
import argparse
import ctypes
import ctypes.wintypes as wt
import os
import socket
import struct
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import engine as en                                    # noqa: E402
import chrome_hello as ch                              # noqa: E402
import fake_hello                                      # noqa: E402
import fooling                                         # noqa: E402

wd = ctypes.WinDLL("WinDivert.dll", use_last_error=True)
WINDIVERT_LAYER_NETWORK = 0


class WINDIVERT_ADDRESS(ctypes.Structure):
    _fields_ = [
        ("Timestamp", ctypes.c_int64), ("Layer", ctypes.c_uint8),
        ("Event", ctypes.c_uint8), ("Sniffed", ctypes.c_uint8),
        ("Outbound", ctypes.c_uint8), ("Loopback", ctypes.c_uint8),
        ("Impostor", ctypes.c_uint8), ("PseudoIPChecksum", ctypes.c_uint8),
        ("PseudoTCPChecksum", ctypes.c_uint8), ("PseudoUDPChecksum", ctypes.c_uint8),
        ("Reserved3", ctypes.c_uint8), ("Reserved2", ctypes.c_uint16),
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


def log(msg):
    sys.stderr.write("[runner] %s\n" % msg)
    sys.stderr.flush()


def tcp_payload(pkt):
    lay = en.packet_layout(pkt)
    if not lay:
        return None, None
    ihl, tcp_off, total = lay
    hdr_len = ((pkt[tcp_off + 12] >> 4) * 4) if tcp_off + 13 <= len(pkt) else 20
    return pkt[tcp_off + hdr_len:total], (ihl, tcp_off, hdr_len)


def dst_ip(pkt):
    try:
        return socket.inet_ntoa(bytes(pkt[16:20]))
    except OSError:
        return ""


def split_into(pkt, pos, seqovl=0):
    """Делит пакет на два сегмента; seqovl — перекрытие sequence."""
    lay = en.packet_layout(pkt)
    if not lay:
        return None
    ihl, tcp_off, total = lay
    hdr_len = (pkt[tcp_off + 12] >> 4) * 4
    payload = pkt[tcp_off + hdr_len:total]
    if not (0 < pos < len(payload)):
        return None
    seq = struct.unpack_from("!I", pkt, tcp_off + 4)[0]
    hdr = bytearray(pkt[:tcp_off + hdr_len])
    start2 = pos - seqovl if seqovl and seqovl < pos else pos
    p1 = bytearray(hdr) + bytearray(payload[:pos])
    p2 = bytearray(hdr) + bytearray(payload[start2:])
    struct.pack_into("!I", p1, tcp_off + 4, seq & 0xFFFFFFFF)
    struct.pack_into("!I", p2, tcp_off + 4, (seq + start2) & 0xFFFFFFFF)
    return en.rebuild(p1), en.rebuild(p2)


def resolve_split_pos(profile, payload, sni_off, sni):
    """Позиция разреза внутри payload.

    Поддерживаются маркеры как в zapret:
      sni     — начало имени
      midsld  — середина second-level domain (youtube в www.youtube.com)
      host    — начало имени
      endhost — конец имени
      <число> — абсолютная позиция
    """
    pos = profile.get("split_pos")
    if isinstance(pos, int):
        return pos
    if not sni:
        return sni_off if sni_off > 0 else 1
    marker = (pos or "sni").lower()
    if marker == "sni" or marker == "host":
        return sni_off if sni_off > 0 else 1
    if marker == "endhost":
        return sni_off + len(sni) - 1
    if marker == "midsld":
        # второй уровень: youtube.com -> "youtube"
        parts = sni.split(".")
        sld = parts[-2] if len(parts) >= 2 else parts[0]
        idx = sni.find(sld)
        rel = idx + len(sld) // 2
        return sni_off + max(1, rel)
    try:
        return int(marker)
    except ValueError:
        return sni_off if sni_off > 0 else 1


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--profile", default="youtube")
    ap.add_argument("--lists", default=os.path.join(os.path.dirname(HERE), "lists"))
    ap.add_argument("--port", default="")
    ap.add_argument("--dry-run", type=int, default=0)
    ap.add_argument("--verbose", action="store_true")
    a = ap.parse_args()

    profile = en.normalize_profile({"name": a.profile})
    lists = en.Lists(a.lists).load_dir()
    ports = a.port or ",".join(str(p) for p in profile["ports"])
    filt = "tcp and (tcp.DstPort == %s)" % ports
    handle = wd.WinDivertOpen(filt.encode(), WINDIVERT_LAYER_NETWORK, 0, 0)
    if not handle or handle == ctypes.c_void_p(-1).value:
        sys.exit("WinDivertOpen failed err=%d (нужны права администратора)"
                 % ctypes.get_last_error())

    print("[runner] профиль: %s" % profile["name"])
    print("[runner] списки: %s" % lists.summary())
    print("[runner] фильтр: %s" % filt)
    print("[runner] seqovl=%s split=%s fake=%s ip_id=%s" % (
        profile["seqovl"], profile["split_pos"], profile["fake"], profile["ip_id"]))
    if a.dry_run:
        print("[runner] dry-run %d c" % a.dry_run)

    buf = ctypes.create_string_buffer(65536)
    n = wt.UINT(0)
    deadline = time.time() + a.dry_run if a.dry_run else None
    stats = {"seen": 0, "handled": 0, "skipped": 0, "fake": 0}

    while True:
        if deadline and time.time() > deadline:
            print("[runner] итог: %s" % stats)
            return
        addr = WINDIVERT_ADDRESS()
        if not wd.WinDivertRecv(handle, buf, 65536, ctypes.byref(n), ctypes.byref(addr)):
            continue
        pkt = buf.raw[:n.value]

        def passthrough():
            wd.WinDivertSend(handle, buf, n.value, ctypes.byref(n), ctypes.byref(addr))

        payload, lay = tcp_payload(pkt)
        if not payload or payload[:1] != b"\x16" or len(payload) < 6 or payload[5] != 1:
            passthrough()
            continue
        sni_off, sni = ch.find_sni_offset(payload)
        if sni_off < 0:
            passthrough()
            continue

        stats["seen"] += 1
        ip = dst_ip(pkt)
        if not lists.allows(sni, ip):
            stats["skipped"] += 1
            if a.verbose:
                print("[runner] пропуск %s (%s) — не в списках" % (sni, ip))
            passthrough()
            continue

        stats["handled"] += 1
        if a.dry_run:
            print("[runner] DRY SNI=%-28s ip=%-15s pos=%d len=%d" % (
                sni, ip, sni_off, len(payload)))
            passthrough()
            continue

        ihl, tcp_off, hdr_len = lay

        # 1) фейк с разрешённым SNI
        if profile["fake"]:
            try:
                fake_hello_bytes = ch.build_chrome_hello(profile["fake_sni"])
                fake_pkt = bytearray(pkt[:tcp_off + hdr_len]) + bytearray(fake_hello_bytes)
                fake_pkt = en.rebuild(fake_pkt, set_ttl=profile["fake_ttl"],
                                      set_ipid=0 if profile["ip_id"] == "zero" else None)
                fb = ctypes.create_string_buffer(fake_pkt, len(fake_pkt))
                fn = wt.UINT(len(fake_pkt))
                if wd.WinDivertSend(handle, fb, len(fake_pkt), ctypes.byref(fn),
                                    ctypes.byref(addr)):
                    stats["fake"] += 1
            except Exception as e:
                log("fake: %s" % e)

        # 2) настоящий ClientHello
        pos = resolve_split_pos(profile, payload, sni_off, sni)
        parts = split_into(pkt, pos, profile["seqovl"]) if profile["split"] else None
        if not parts:
            # без разбиения: правим ip_id и отправляем целиком
            fixed = bytearray(pkt)
            if profile["ip_id"] == "zero":
                en.rebuild(fixed, set_ipid=0)
            ob = ctypes.create_string_buffer(bytes(fixed), len(fixed))
            on = wt.UINT(len(fixed))
            wd.WinDivertSend(handle, ob, len(fixed), ctypes.byref(on), ctypes.byref(addr))
        else:
            for seg in parts:
                if profile["ip_id"] == "zero":
                    seg = bytes(en.rebuild(bytearray(seg), set_ipid=0))
                sb = ctypes.create_string_buffer(seg, len(seg))
                sn = wt.UINT(len(seg))
                wd.WinDivertSend(handle, sb, len(seg), ctypes.byref(sn), ctypes.byref(addr))

        if stats["handled"] <= 20 or stats["handled"] % 100 == 0:
            print("[runner] #%d SNI=%-28s ip=%-15s pos=%d seqovl=%d fake=%d" % (
                stats["handled"], sni, ip, pos, profile["seqovl"], stats["fake"]))


if __name__ == "__main__":
    main()
