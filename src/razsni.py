"""
fake_hello.py — сборка фейкового TLS ClientHello с подменённым SNI.

Зачем
-----
Фильтр в сети пропускает соединение, если видит валидный TLS-хендшейк
к разрешённому домену. Стратегия обхода: перед настоящим ClientHello
отправить копию, в которой SNI подменён на разрешённый (www.google.com),
а TTL/IP-ID испорчены так, чтобы до сервера она не дошла.

  клиент -> DPI:  ClientHello с SNI=www.google.com   (фейк, умирает в сети)
  клиент -> сервер: настоящий ClientHello с SNI=www.youtube.com

DPI видит разрешённый домен первым; сервер фейк не получает.

Модуль строит фейк сам, из байтов — по структуре RFC 8446:
  record(5) + handshake(4) + client_version(2) + random(32)
  + session_id + cipher_suites + compression + extensions(SNI)
"""
import struct


def _u8(n):
    return struct.pack("!B", n & 0xFF)


def _u16(n):
    return struct.pack("!H", n & 0xFFFF)


def _u24(n):
    return struct.pack("!I", n & 0xFFFFFF)[1:]


def build_fake_hello(sni: str, version: int = 0x0303,
                     session_id: bytes = None, random: bytes = None):
    """Собирает полный TLS ClientHello с заданным SNI.

    Возвращает байты одной TLS-записи (content_type=22 handshake).
    """
    if session_id is None:
        session_id = b"\x00" * 32          # фиксированная, а не случайная
    if random is None:
        random = bytes(range(32))          # детерминированно для тестов

    name = sni.encode("ascii")

    # --- расширение server_name (тип 0) ---
    sni_body = _u16(len(name) + 3) + b"\x00" + _u16(len(name)) + name
    ext_sni = _u16(0) + _u16(len(sni_body)) + sni_body

    # --- расширения минимального набора, как у обычного браузера ---
    exts = []
    exts.append(ext_sni)                                  # server_name
    exts.append(_u16(10) + _u16(4) + _u16(0x0004) + _u16(0x0017))   # supported_groups
    exts.append(_u16(11) + _u16(2) + b"\x01\x00")          # ec_point_formats
    exts.append(_u16(13) + _u16(0))                        # signature_algorithms
    exts.append(_u16(16) + _u16(0))                        # application_layer_protocol
    exts.append(_u16(43) + _u16(3) + b"\x02\x03\x04")      # supported_versions (TLS1.3)
    exts_block = b"".join(exts)

    cipher_suites = _u16(2) + _u16(0x1301)                 # TLS_AES_128_GCM_SHA256
    compression = b"\x01\x00"                              # null

    body = (
        _u16(version)
        + random
        + _u8(len(session_id)) + session_id
        + cipher_suites
        + compression
        + _u16(len(exts_block)) + exts_block
    )

    handshake = b"\x01" + _u24(len(body)) + body
    # версия записи — 0x0301 (TLS 1.0 в обёртке), как шлют браузеры;
    # реальная версия внутри handshake — 0x0303 / supported_versions
    record = b"\x16" + _u16(0x0301) + _u16(len(handshake)) + handshake
    return record


def replace_sni(hello: bytes, new_sni: str):
    """Подменяет SNI в готовом ClientHello, сохраняя длины.

    Возвращает (новые байты, ok). Если новое имя длиннее исходного —
    длины не сойдутся, и подмена невозможна без пересборки.
    """
    p = 43
    try:
        sid_len = hello[p]
        p += 1 + sid_len
        cs_len = struct.unpack_from("!H", hello, p)[0]
        p += 2 + cs_len
        comp_len = hello[p]
        p += 1 + comp_len
        ext_total = struct.unpack_from("!H", hello, p)[0]
        p += 2
        end = p + ext_total
        while p + 4 <= end:
            ext_type, ext_len = struct.unpack_from("!HH", hello, p)
            if ext_type == 0:
                body = p + 4
                name_len = struct.unpack_from("!H", hello, body + 3)[0]
                name_off = body + 5
                new = new_sni.encode("ascii")
                if len(new) != name_len:
                    return None, False
                out = bytearray(hello)
                out[name_off:name_off + name_len] = new
                return bytes(out), True
            p += 4 + ext_len
    except (IndexError, struct.error):
        pass
    return None, False


def patch_ip_ttl(pkt: bytes, ttl: int = 1) -> bytes:
    """Ставит малый TTL и пересчитывает все длины/контрольные суммы.

    ВАЖНО: если размер payload изменился (фейк короче настоящего hello),
    нужно обновить IP total_len, TCP-заголовок и контрольные суммы —
    иначе WinDivertSend отвергнет пакет (ошибка 122).
    """
    ihl = (pkt[0] & 0x0F) * 4
    tcp_off = ihl + ((pkt[ihl + 12] >> 4) * 4)
    out = bytearray(pkt)
    out[8] = ttl

    # длины под фактический размер
    struct.pack_into("!H", out, 2, len(out))          # IP total length

    # IP checksum
    out[10:12] = b"\x00\x00"
    s = sum(struct.unpack("!%dH" % (ihl // 2), bytes(out[:ihl])))
    while s >> 16:
        s = (s & 0xFFFF) + (s >> 16)
    struct.pack_into("!H", out, 10, (~s) & 0xFFFF)

    # TCP checksum
    struct.pack_into("!H", out, tcp_off + 16, 0)
    pseudo = bytes(out[12:20]) + struct.pack("!BBH", 0, 6, len(out) - ihl)
    struct.pack_into("!H", out, tcp_off + 16, _tcp_checksum(pseudo, bytes(out[ihl:])))
    return bytes(out)


def _tcp_checksum(pseudo: bytes, tcp: bytes) -> int:
    data = pseudo + tcp
    if len(data) % 2:
        data += b"\x00"
    s = sum(struct.unpack("!%dH" % (len(data) // 2), data))
    while s >> 16:
        s = (s & 0xFFFF) + (s >> 16)
    return (~s) & 0xFFFF


def patch_ipid(pkt: bytes, ipid: int) -> bytes:
    """Подменяет IP identification и пересчитывает контрольную сумму IP."""
    ihl = (pkt[0] & 0x0F) * 4
    out = bytearray(pkt[:ihl])
    struct.pack_into("!H", out, 4, ipid & 0xFFFF)
    out[10:12] = b"\x00\x00"
    s = sum(struct.unpack("!%dH" % (ihl // 2), bytes(out)))
    while s >> 16:
        s = (s & 0xFFFF) + (s >> 16)
    struct.pack_into("!H", out, 10, (~s) & 0xFFFF)
    return bytes(out) + pkt[ihl:]
