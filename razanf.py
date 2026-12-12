"""
Проверка доменов из domains.txt (список antifilter.download).

Запуск:
    python razanf.py            — без движка
    python razanf.py with       — с движком
"""
import os
import socket
import ssl
import subprocess
import sys
import threading
import time

BASE = os.path.dirname(os.path.abspath(__file__))
EXE = os.path.join(BASE, "razsplitcore.exe")
LIST = r"C:\Users\anima\OneDrive\Desktop\domains.txt"

ROOT_NAMES = {
    "youtube": "YouTube", "googlevideo": "YouTube", "ytimg": "YouTube",
    "ggpht": "YouTube", "googleapis": "Google", "google": "Google",
    "gstatic": "Google", "withgoogle": "Google",
    "discord": "Discord", "discordapp": "Discord",
    "telegram": "Telegram", "t.me": "Telegram", "tdesktop": "Telegram",
    "telesco.pe": "Telegram",
    "instagram": "Instagram", "cdninstagram": "Instagram",
    "facebook": "Facebook", "fbcdn": "Facebook", "fb": "Facebook",
    "messenger": "Facebook",
    "twitter": "X", "twimg": "X", "x.com": "X", "t.co": "X",
    "whatsapp": "WhatsApp",
    "openai": "AI", "chatgpt": "AI", "oaistatic": "AI",
    "oaiusercontent": "AI", "anthropic": "AI", "claude": "AI",
    "gemini": "AI", "perplexity": "AI", "grok": "AI",
    "spotify": "Media", "scdn.co": "Media", "tiktok": "Media",
    "soundcloud": "Media", "twitch": "Media", "reddit": "Media",
    "roblox": "Games", "supercell": "Games", "photonengine": "Games",
    "kineticgames": "Games", "unity": "Games",
    "linkedin": "Прочее", "signal": "Прочее", "viber": "Прочее",
    "rutracker": "Прочее", "torproject": "Прочее", "protonmail": "Прочее",
    "proton": "Прочее", "mega.nz": "Прочее", "patreon": "Прочее",
    "canva": "Прочее", "figma": "Прочее", "notion": "Прочее",
    "atlassian": "Прочее", "jetbrains": "Прочее", "cisco": "Прочее",
    "intel": "Прочее", "nvidia": "Прочее", "amd": "Прочее",
}


def root_of(host):
    p = host.split(".")
    if len(p) >= 2:
        return p[-2] + "." + p[-1]
    return host


def service_of(host):
    for key, name in ROOT_NAMES.items():
        if key in host.lower():
            return name
    return "другое"


def probe(host, timeout=5.0):
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
    except socket.gaierror:
        return "DNS", ""
    except Exception:
        return "ERR", ""

    ctx = ssl.create_default_context()
    try:
        s = socket.create_connection((ip, 443), timeout=timeout)
    except (socket.timeout, TimeoutError):
        return "IP", ip
    except ConnectionResetError:
        return "IP", ip
    except OSError:
        return "ERR", ip

    try:
        ctx.wrap_socket(s, server_hostname=host).close()
        return "OK", ip
    except (socket.timeout, TimeoutError):
        return "SNI", ip
    except ssl.SSLCertVerificationError:
        return "SNI", ip
    except Exception:
        return "SNI", ip
    finally:
        try:
            s.close()
        except Exception:
            pass


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "without"
    proc = None
    if mode == "with":
        proc = subprocess.Popen([EXE], cwd=BASE,
                                stdout=subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        time.sleep(3)

    with open(LIST, encoding="utf-8", errors="ignore") as f:
        hosts = [l.strip() for l in f
                 if l.strip() and not l.strip().startswith("#")]

    print("проверяю %d доменов...\n" % len(hosts))

    res = {}
    lock = threading.Lock()

    def work(h):
        st, ip = probe(h)
        with lock:
            res[h] = (st, ip)

    ths = [threading.Thread(target=work, args=(h,)) for h in hosts]
    for t in ths:
        t.start()
    for t in ths:
        t.join(timeout=30)

    # группируем
    groups = {}
    for h in hosts:
        st, ip = res.get(h, ("?", ""))
        svc = service_of(h)
        groups.setdefault(svc, []).append((h, st, ip))

    counts = {"OK": 0, "SNI": 0, "IP": 0, "DNS": 0, "ERR": 0, "?": 0}
    for h in hosts:
        st, _ = res.get(h, ("?", ""))
        counts[st] = counts.get(st, 0) + 1

    print("=" * 72)
    for svc in sorted(groups):
        rows = groups[svc]
        ok = sum(1 for _, st, _ in rows if st == "OK")
        print("\n  %s  (%d из %d работает)" % (svc, ok, len(rows)))
        print("  " + "-" * 68)
        for h, st, ip in rows:
            mark = "OK" if st == "OK" else "--"
            print("  %s %-42s %-5s %s" % (mark, h, st, ip))

    print()
    print("=" * 72)
    print("  ИТОГО: %d доменов" % len(hosts))
    print("    работает ......... %d" % counts["OK"])
    print("    блок по имени .... %d   (обход движком)" % counts["SNI"])
    print("    блок по адресу ... %d   (нужен прокси)" % counts["IP"])
    print("    нет DNS .......... %d" % counts["DNS"])
    print("    ошибки ........... %d" % (counts["ERR"] + counts["?"]))
    print("=" * 72)

    if proc:
        proc.terminate()


if __name__ == "__main__":
    main()
