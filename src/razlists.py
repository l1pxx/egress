"""
engine.py — движок стратегий: списки, профили, десинк.

Собственная реализация, без внешних программ. Компоненты:

  1. Списки (hostlist / ipset)
     - домены и IP-подсети в отдельных файлах;
     - сопоставление по SNI и по адресу назначения.

  2. Профили (strategy)
     - набор правил, каждое со своими фильтрами и действием;
     - правила проверяются по порядку, срабатывает первое подходящее.

  3. Действия (desync)
     - seqovl: перекрытие sequence
     - split:  разбиение ClientHello
     - fake:   браузерный фейк с подменённым SNI
     - ipid:   подмена IP identification

Профиль описывается словарём — так его легко менять из GUI.
"""
import ipaddress
import os
import struct


# ------------------------------------------------------------------ списки
class HostList:
    """Список доменов. Поддомены наследуются, ^host — точное совпадение."""

    def __init__(self, path=None):
        self.exact = set()
        self.suffix = set()
        if path:
            self.load(path)

    def load(self, path):
        if not os.path.exists(path):
            return
        with open(path, "r", encoding="utf-8", errors="ignore") as f:
            for line in f:
                line = line.strip().lower()
                if not line or line.startswith("#"):
                    continue
                if line.startswith("^"):
                    self.exact.add(line[1:])
                else:
                    self.suffix.add(line.lstrip("."))

    def match(self, host):
        h = (host or "").lower().rstrip(".")
        if h in self.exact:
            return True
        return any(h == d or h.endswith("." + d) for d in self.suffix)


class IpSet:
    """Список подсетей и адресов."""

    def __init__(self, path=None):
        self.nets = []
        if path:
            self.load(path)

    def load(self, path):
        if not os.path.exists(path):
            return
        with open(path, "r", encoding="utf-8", errors="ignore") as f:
            for line in f:
                line = line.strip()
                if not line or line.startswith("#"):
                    continue
                try:
                    self.nets.append(ipaddress.ip_network(line, strict=False))
                except ValueError:
                    continue

    def match(self, ip):
        try:
            addr = ipaddress.ip_address(ip)
        except ValueError:
            return False
        return any(addr in n for n in self.nets)


class Lists:
    """Каталог списков: включающие и исключающие."""

    def __init__(self, base_dir):
        self.base = base_dir
        self.host = HostList()
        self.host_exclude = HostList()
        self.ipset = IpSet()
        self.ipset_exclude = IpSet()

    def load_dir(self, host_files=("hosts.txt",), exclude_host_files=("hosts-exclude.txt",),
                 ip_files=("ipset.txt",), exclude_ip_files=("ipset-exclude.txt",)):
        for f in host_files:
            self.host.load(os.path.join(self.base, f))
        for f in exclude_host_files:
            self.host_exclude.load(os.path.join(self.base, f))
        for f in ip_files:
            self.ipset.load(os.path.join(self.base, f))
        for f in exclude_ip_files:
            self.ipset_exclude.load(os.path.join(self.base, f))
        return self

    def allows(self, host, ip):
        """Нужно ли обрабатывать пакет: host/ip в списке и не в исключениях."""
        if ip and self.ipset_exclude.match(ip):
            return False
        if host and self.host_exclude.match(host):
            return False
        if host and self.host.match(host):
            return True
        if ip and self.ipset.match(ip):
            return True
        return False

    def summary(self):
        return {
            "hosts": len(self.host.suffix) + len(self.host.exact),
            "hosts_exclude": len(self.host_exclude.suffix) + len(self.host_exclude.exact),
            "ipsets": len(self.ipset.nets),
            "ipsets_exclude": len(self.ipset_exclude.nets),
        }


# ------------------------------------------------------------------ профиль
DEFAULT_PROFILE = {
    "name": "youtube",
    # фильтры
    "ports": [443],
    "use_hostlist": True,
    "use_ipset": True,
    # фейковый хендшейк
    "fake": True,
    "fake_sni": "www.google.com",
    "fake_ttl": 8,
    # настоящее соединение
    "split": True,
    "split_pos": "midsld",    # "sni" | "midsld" | число
    "seqovl": 568,
    "ip_id": "zero",          # "zero" | None
    "fooling": [],            # badsum, badseq, ts, ttl
}


def normalize_profile(p):
    out = dict(DEFAULT_PROFILE)
    out.update(p or {})
    return out


# ------------------------------------------------------------------ утилиты
def _csum(data: bytes) -> int:
    if len(data) % 2:
        data += b"\x00"
    s = sum(struct.unpack("!%dH" % (len(data) // 2), data))
    while s >> 16:
        s = (s & 0xFFFF) + (s >> 16)
    return (~s) & 0xFFFF


def packet_layout(pkt):
    """Возвращает (ihl, tcp_offset, total_len) для IPv4/TCP."""
    if len(pkt) < 40 or (pkt[0] >> 4) != 4:
        return None
    ihl = (pkt[0] & 0x0F) * 4
    if ihl < 20 or ihl > len(pkt):
        return None
    tcp_off = ihl
    total = struct.unpack("!H", pkt[2:4])[0]
    if total > len(pkt) or total < tcp_off + 20:
        return None
    return ihl, tcp_off, total


def rebuild(pkt: bytearray, set_ipid=None, set_ttl=None) -> bytes:
    """Пересчитывает длины и контрольные суммы после правок."""
    ihl = (pkt[0] & 0x0F) * 4
    if ihl < 20 or ihl > len(pkt):
        raise ValueError("плохой IP-заголовок")
    tcp_off = ihl
    if len(pkt) < tcp_off + 20:
        raise ValueError("пакет короче TCP-заголовка")
    struct.pack_into("!H", pkt, 2, len(pkt))
    if set_ipid is not None:
        struct.pack_into("!H", pkt, 4, set_ipid & 0xFFFF)
    if set_ttl is not None:
        pkt[8] = set_ttl & 0xFF
    pkt[10:12] = b"\x00\x00"
    struct.pack_into("!H", pkt, 10, _csum(bytes(pkt[:ihl])))
    struct.pack_into("!H", pkt, tcp_off + 16, 0)
    pseudo = bytes(pkt[12:20]) + struct.pack("!BBH", 0, 6, len(pkt) - ihl)
    struct.pack_into("!H", pkt, tcp_off + 16, _csum(pseudo + bytes(pkt[ihl:])))
    return bytes(pkt)
