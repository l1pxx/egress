"""
chrome_hello.py — сборка браузерного ClientHello с нуля.

Зачем свой генератор, а не шаблон-файл:
  шаблон zapret жёстко привязан к одной версии Chrome и содержит ECH,
  который быстро устаревает. Генератор собирает хендшейк из параметров
  и умеет подменять SNI без пересчёта всей структуры.

Структура (RFC 8446 / RFC 6066):
  record(5)        content_type=22, version=0x0301, length
  handshake(4)     type=1, length(3)
  client_version   0x0303
  random           32 случайных байта
  session_id       длина + N байт
  cipher_suites    длина + список
  compression      длина + 0
  extensions       длина + список расширений
"""
import os
import struct


def _u8(n):
    return struct.pack("!B", n & 0xFF)


def _u16(n):
    return struct.pack("!H", n & 0xFFFF)


def _u24(n):
    return struct.pack("!I", n & 0xFFFFFF)[1:]


def _u16_len_pad(n):
    """Полезная нагрузка заданной длины (для ECH-блока)."""
    return os.urandom(max(0, n))


# Набор шифров как у современного Chrome (TLS 1.3 + TLS 1.2 fallback)
CIPHERS = [
    0x1301, 0x1302, 0x1303,       # TLS 1.3
    0xC02B, 0xC02F, 0xC02C, 0xC030, 0xCCA9, 0xCCA8, 0xC013, 0xC014, 0x009C, 0x009D,
    0x002F, 0x0035,
]

GROUPS = [0x001D, 0x0017, 0x0018]           # x25519, secp256r1, secp384r1
SIG_ALGS = [0x0403, 0x0804, 0x0401, 0x0503, 0x0805, 0x0501, 0x0806, 0x0601]


def _ext(t, body):
    return _u16(t) + _u16(len(body)) + body


def build_chrome_hello(sni: str, random_bytes: bytes = None,
                       session_id: bytes = None, alpn=("h2", "http/1.1"),
                       extra_padding: int = 0):
    """Собирает ClientHello, неотличимый по структуре от Chrome."""
    if random_bytes is None:
        random_bytes = os.urandom(32)
    if session_id is None:
        session_id = os.urandom(32)

    name = sni.encode("ascii")

    exts = []
    # server_name (0)
    sni_body = _u16(len(name) + 3) + b"\x00" + _u16(len(name)) + name
    exts.append(_ext(0, sni_body))
    # extended_master_secret (23)
    exts.append(_ext(23, b""))
    # renegotiation_info (65281)
    exts.append(_ext(65281, b"\x00"))
    # supported_groups (10)
    exts.append(_ext(10, _u16(len(GROUPS) * 2) + b"".join(_u16(g) for g in GROUPS)))
    # ec_point_formats (11)
    exts.append(_ext(11, b"\x01\x00"))
    # session_ticket (35)
    exts.append(_ext(35, b""))
    # ALPN (16)
    alpn_body = b"".join(_u8(len(p)) + p.encode() for p in alpn)
    exts.append(_ext(16, _u16(len(alpn_body)) + alpn_body))
    # status_request (5)
    exts.append(_ext(5, b"\x01\x00\x00\x01\x00"))
    # signed_certificate_timestamp (18)
    exts.append(_ext(18, b""))
    # delegated_credentials (34)
    exts.append(_ext(34, _u16(10) + b"\x04\x03\x05\x03\x06\x03\x08\x07\x08\x04"))
    # key_share (51) — два ключа, как у Chrome: x25519 + secp256r1
    share1 = os.urandom(32)
    share2 = os.urandom(65)
    ks = _u16(len(share1) + 4 + len(share2) + 5)
    ks += _u16(0x001D) + _u16(len(share1)) + share1
    ks += _u16(0x0017) + _u16(len(share2)) + share2
    exts.append(_ext(51, ks))
    # supported_versions (43): TLS 1.3, 1.2
    exts.append(_ext(43, b"\x06\x03\x04\x03\x03\x03\x02\x03\x01"))
    # signature_algorithms (13)
    exts.append(_ext(13, _u16(len(SIG_ALGS) * 2) + b"".join(_u16(s) for s in SIG_ALGS)))
    # psk_key_exchange_modes (45)
    exts.append(_ext(45, b"\x01\x01"))
    # record_size_limit (28)
    exts.append(_ext(28, _u16(16385)))
    # compress_certificate (27)
    exts.append(_ext(27, b"\x02\x00\x02\x00"))
    # ECH (65037) — зашифрованный SNI: браузер шлёт его всегда, если сервер умеет
    ech = _u16(0xFE0D) + _u16(1) + _u16(0x0020) + os.urandom(32) + _u16(0) + _u16_len_pad(248)
    exts.append(_ext(65037, ech))
    if extra_padding:
        exts.append(_ext(21, b"\x00" * extra_padding))

    exts_block = b"".join(exts)
    cs = _u16(len(CIPHERS) * 2) + b"".join(_u16(c) for c in CIPHERS)

    body = (
        _u16(0x0303)
        + random_bytes
        + _u8(len(session_id)) + session_id
        + cs
        + b"\x01\x00"
        + _u16(len(exts_block)) + exts_block
    )
    hs = b"\x01" + _u24(len(body)) + body
    return b"\x16" + _u16(0x0301) + _u16(len(hs)) + hs


def find_sni_offset(hello: bytes):
    """Смещение имени SNI в готовом ClientHello (без повторного разбора TCP)."""
    if len(hello) < 50 or hello[0] != 0x16 or hello[5] != 0x01:
        return -1, ""
    try:
        p = 43
        p += 1 + hello[p]
        p += 2 + struct.unpack_from("!H", hello, p)[0]
        p += 1 + hello[p]
        total = struct.unpack_from("!H", hello, p)[0]
        p += 2
        end = min(len(hello), p + total)
        while p + 4 <= end:
            t, l = struct.unpack_from("!HH", hello, p)
            if t == 0:
                name_len = struct.unpack_from("!H", hello, p + 7)[0]
                off = p + 9
                name = hello[off:off + name_len]
                if all(32 < b < 127 or b == 46 for b in name):
                    return off, name.decode("ascii")
            p += 4 + l
    except (IndexError, struct.error):
        pass
    return -1, ""
