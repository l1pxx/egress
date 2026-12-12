"""
Распознавание голосового трафика по содержимому.

Идея: не угадывать по портам, а смотреть на сам пакет.
STUN (установка соединения) отличается от голоса размером и структурой.

STUN:
  - первые 2 бита = 00
  - байт 1 = тип сообщения
  - magic cookie = 0x2112A442 (в байтах 4-7)
  - обычно 20-100 байт

Медиа (RTP/Discord/Photon):
  - больше 40 байт
  - не STUN
"""
import socket
import struct


def is_stun(payload):
    """Проверяет, STUN ли это."""
    if len(payload) < 20:
        return False
    # первые 2 бита должны быть 00
    if payload[0] & 0xC0:
        return False
    # magic cookie
    if payload[4:8] != b"\x21\x12\xa4\x42":
        return False
    return True


def is_quic(payload):
    """QUIC: старший бит первого байта = 1, длинный заголовок."""
    if len(payload) < 5:
        return False
    b = payload[0]
    if not (b & 0x80):
        return False
    # версия должна быть известной (обычно 1)
    ver = struct.unpack("!I", payload[1:5])[0]
    return ver in (0x00000001, 0x6b3343cf)


def classify(payload, dport):
    """Определяет тип трафика."""
    if is_stun(payload):
        # STUN — это установка соединения, не медиа
        return "stun"
    if is_quic(payload):
        return "quic"
    if len(payload) < 12:
        return "tiny"
    return "media"


def describe(payload, dport):
    """Подробно."""
    n = len(payload)
    t = classify(payload, dport)
    first = payload[0] if payload else 0
    return "%s len=%d first=0x%02X" % (t, n, first)


if __name__ == "__main__":
    # тесты
    stun = b"\x00\x01\x00\x08" + b"\x21\x12\xa4\x42" + b"\x00" * 12
    print("STUN:", is_stun(stun), classify(stun, 3478))

    voice = b"\x80\x78" + b"\x00" * 100
    print("голос:", classify(voice, 50000))

    quic = b"\xc0\x00\x00\x00\x01" + b"\x00" * 50
    print("QUIC:", is_quic(quic), classify(quic, 443))

    tiny = b"\x00" * 8
    print("мелкий:", classify(tiny, 123))
