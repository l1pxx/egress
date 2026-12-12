"""
fooling.py — фейковые пакеты, которые DPI примет, а сеть отбросит.

Идея
----
Фильтр (DPI) в сети читает TCP-поток и решает судьбу соединения по SNI.
Но DPI — не полноценный TCP-стек: он не проверяет контрольные суммы
и не сверяет sequence numbers с реальным состоянием.

Значит можно отправить копию ClientHello с испорченным полем:
  DPI её прочитает (и решит, что домен разрешён / хендшейк начат),
  а настоящий TCP-стек сервера её отбросит как битую.

Режимы:
  badsum — неверная TCP-контрольная сумма. Сервер отбросит, DPI прочитает.
  badseq — sequence number сдвинут назад. Сервер отбросит как дубль,
           DPI увидит новый «клиентский хелло».
  ts     — испорченные TCP timestamps.
  ttl    — малый TTL: пакет умирает на первом маршрутизаторе после DPI.

Порядок отправки: фейк(и) -> настоящий ClientHello.
"""
import struct


def _csum16(data: bytes) -> int:
    if len(data) % 2:
        data += b"\x00"
    s = sum(struct.unpack("!%dH" % (len(data) // 2), data))
    while s >> 16:
        s = (s & 0xFFFF) + (s >> 16)
    return (~s) & 0xFFFF


def _offset_tcp(pkt: bytes):
    """Смещение начала TCP-заголовка.

    ВАЖНО: data offset лежит в байте 12 ОТ НАЧАЛА TCP-заголовка,
    то есть по адресу ihl+12. Раньше эта функция давала tcp_off для
    сдвига, но все потребители считали его за начало заголовка —
    из-за этого checksum писалась в середину пакета.
    """
    ihl = (pkt[0] & 0x0F) * 4
    return ihl, ihl


def _tcp_hdr_len(pkt: bytes) -> int:
    ihl = (pkt[0] & 0x0F) * 4
    return (pkt[ihl + 12] >> 4) * 4 if ihl + 13 < len(pkt) else 20


def fix_all(pkt: bytearray) -> bytes:
    """Пересчитывает IP и TCP контрольные суммы и длину IP."""
    ihl, tcp_off = _offset_tcp(pkt)
    struct.pack_into("!H", pkt, 2, len(pkt))
    pkt[10:12] = b"\x00\x00"
    struct.pack_into("!H", pkt, 10, _csum16(bytes(pkt[:ihl])))
    struct.pack_into("!H", pkt, tcp_off + 16, 0)
    pseudo = bytes(pkt[12:20]) + struct.pack("!BBH", 0, 6, len(pkt) - ihl)
    struct.pack_into("!H", pkt, tcp_off + 16, _csum16(pseudo + bytes(pkt[ihl:])))
    return bytes(pkt)


def break_sum(pkt: bytes) -> bytes:
    """Портит TCP-контрольную сумму (badsum). Стек отбросит, DPI — нет."""
    ihl, tcp_off = _offset_tcp(pkt)
    out = bytearray(pkt)
    out[tcp_off + 16] ^= 0xFF
    out[tcp_off + 17] ^= 0xFF
    return bytes(out)


def shift_seq(pkt: bytes, delta: int = -10000) -> bytes:
    """Сдвигает sequence number назад (badseq). Стек отбросит как дубль."""
    ihl, tcp_off = _offset_tcp(pkt)
    seq = struct.unpack_from("!I", pkt, tcp_off + 4)[0]
    out = bytearray(pkt)
    struct.pack_into("!I", out, tcp_off + 4, (seq + delta) & 0xFFFFFFFF)
    return fix_all(out)


def shift_ack(pkt: bytes, delta: int = -66000) -> bytes:
    """Сдвигает ack number — используется вместе с badseq."""
    ihl, tcp_off = _offset_tcp(pkt)
    ack = struct.unpack_from("!I", pkt, tcp_off + 8)[0]
    out = bytearray(pkt)
    struct.pack_into("!I", out, tcp_off + 8, (ack + delta) & 0xFFFFFFFF)
    return fix_all(out)


def set_ttl(pkt: bytes, ttl: int) -> bytes:
    """Ставит TTL: пакет умирает по пути, DPI стоит раньше."""
    out = bytearray(pkt)
    out[8] = ttl & 0xFF
    return fix_all(out)


def corrupt_ts(pkt: bytes, delta: int = -600000) -> bytes:
    """Портит TCP timestamp option (TSval). Требует наличия опции."""
    ihl, tcp_off = _offset_tcp(pkt)
    data_off = (pkt[tcp_off + 12] >> 4) * 4
    if data_off <= 20:
        return set_ttl(pkt, 1)          # нет опций — откат на TTL
    out = bytearray(pkt)
    p = tcp_off + 20
    end = tcp_off + data_off
    while p < end:
        kind = out[p]
        if kind == 0:
            break
        if kind == 1:
            p += 1
            continue
        if p + 1 >= end:
            break
        ln = out[p + 1]
        if kind == 8 and ln == 10:       # timestamps
            tsval = struct.unpack_from("!I", out, p + 2)[0]
            struct.pack_into("!I", out, p + 2, (tsval + delta) & 0xFFFFFFFF)
            return fix_all(out)
        p += ln
    return set_ttl(pkt, 1)


def make_fakes(pkt: bytes, modes, badseq_delta=-10000, badack_delta=-66000,
               ttl=1, ts_delta=-600000):
    """Собирает список испорченных копий пакета по заданным режимам."""
    out = []
    for m in modes:
        if m == "badsum":
            out.append(break_sum(pkt))
        elif m == "badseq":
            q = shift_seq(pkt, badseq_delta)
            q = shift_ack(q, badack_delta)
            out.append(q)
        elif m == "ts":
            out.append(corrupt_ts(pkt, ts_delta))
        elif m == "ttl":
            out.append(set_ttl(pkt, ttl))
    return out
