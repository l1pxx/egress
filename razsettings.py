"""
razsettings.py — настройки движка для GUI.

Читает и пишет config/engine.json. Пользователь никогда не трогает
файлы руками — всё делается через интерфейс.
"""
import json
import os

DEFAULTS = {
    "tcp": {"port": 443, "pattern": "patterns/tls_google.bin"},
    "fake": {"ttl": 8, "repeats": 6, "autottl": 2, "cutoff": 0},
    "udp": {
        "enabled": True,
        "quic": True,
        "quic_pattern": "patterns/quic_google.bin",
        "repeats": 6,
        "autottl": 2,
        "cutoff": 0,
        "ports": [
            {"from": 19294, "to": 19344, "comment": "голос Discord"},
            {"from": 50000, "to": 50100, "comment": "голос Discord / Vivox"},
            {"from": 57000, "to": 60100, "comment": "голос Phasmophobia"},
        ],
        "nets": [
            {"net": "162.159.0.0", "bits": 16, "comment": "Cloudflare"},
            {"net": "162.158.0.0", "bits": 16, "comment": "Cloudflare"},
        ],
    },
}


def _path(app_dir):
    return os.path.join(app_dir, "config", "engine.json")


def load(app_dir):
    """Читает engine.json. Недостающие поля берёт из DEFAULTS."""
    p = _path(app_dir)
    data = {}
    try:
        with open(p, "r", encoding="utf-8") as f:
            txt = f.read()
        clean = "\n".join(l for l in txt.splitlines()
                          if not l.strip().startswith("#"))
        data = json.loads(clean)
    except Exception:
        data = {}

    out = {}
    for section, defs in DEFAULTS.items():
        sec = data.get(section, {}) or {}
        merged = dict(defs)
        merged.update({k: v for k, v in sec.items() if not k.startswith("_")})
        out[section] = merged
    return out


def save(app_dir, data):
    """Пишет engine.json. Возвращает (ok, error)."""
    p = _path(app_dir)
    try:
        out = {"_comment": "Настройки движка. Правится через вкладку «Настройки»."}
        for section in DEFAULTS:
            if section in data:
                out[section] = data[section]
        with open(p, "w", encoding="utf-8") as f:
            json.dump(out, f, ensure_ascii=False, indent=2)
        return True, ""
    except Exception as e:
        return False, str(e)[:200]


def save_ports(app_dir, ports):
    """Меняет только список портов голоса. ports = [[from, to], ...]"""
    data = load(app_dir)
    data["udp"]["ports"] = [{"from": int(a), "to": int(b)} for a, b in ports]
    return save(app_dir, data)


def ports_text(data):
    """Список портов строкой для показа."""
    ports = data.get("udp", {}).get("ports", [])
    return ", ".join("%s-%s" % (p.get("from"), p.get("to")) for p in ports)
