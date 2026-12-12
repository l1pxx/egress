"""
raztest.py — проверка всех приёмов движка.

Для каждого приёма: запускает движок с временной стратегией,
проверяет видео-хост, записывает результат.
Удобно запускать после правок движка.

Запуск (права администратора):
    python raztest.py
"""
import json
import os
import socket
import ssl
import subprocess
import sys
import time

BASE = os.path.dirname(os.path.abspath(__file__))
EXE = os.path.join(BASE, "razsplitcore.exe")
CFG = os.path.join(BASE, "config", "strategies.json")
TARGET = "redirector.googlevideo.com"     # видео — самый сложный случай
HOSTS = "hosts-youtube.txt"


def tls_ok(host=TARGET, timeout=5.0):
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
        ctx = ssl.create_default_context()
        s = socket.create_connection((ip, 443), timeout=timeout)
        ctx.wrap_socket(s, server_hostname=host).close()
        return True
    except Exception:
        return False


def write_strategy(name, steps):
    data = {
        "strategies": [{
            "name": name,
            "description": "тест",
            "items": HOSTS,
            "steps": steps,
        }]
    }
    with open(CFG, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)


def test(name, steps, attempts=3):
    write_strategy(name, steps)
    p = subprocess.Popen([EXE], cwd=BASE,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                         creationflags=subprocess.CREATE_NO_WINDOW)
    time.sleep(1.5)
    # проверяем, что движок не упал
    if p.poll() is not None:
        return False, "движок упал"
    ok = sum(1 for _ in range(attempts) if tls_ok())
    try:
        p.terminate()
        p.wait(timeout=3)
    except Exception:
        p.kill()
    return ok > 0, "%d/%d" % (ok, attempts)


CASES = [
    ("multisplit", [
        {"action": "ipid", "mode": "zero"},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": "patterns/tls_google.bin"},
        {"action": "drop"},
    ]),
    ("fake", [
        {"action": "fake", "sni": "www.google.com", "ttl": 8},
        {"action": "drop"},
    ]),
    ("fakedsplit", [
        {"action": "fakedsplit", "sni": "www.google.com", "ttl": 8,
         "at": "sni", "to": "pos"},
        {"action": "drop"},
    ]),
    ("disorder", [
        {"action": "disorder", "at": "midsld"},
        {"action": "drop"},
    ]),
    ("multidisorder", [
        {"action": "multidisorder", "parts": 4},
        {"action": "drop"},
    ]),
    ("hostfakesplit", [
        {"action": "hostfakesplit", "sni": "www.google.com", "ttl": 8},
        {"action": "drop"},
    ]),
    ("tamper-random", [
        {"action": "tamper", "tamper": "random"},
        {"action": "drop"},
    ]),
    ("tamper-tlsver", [
        {"action": "tamper", "tamper": "tlsver"},
        {"action": "drop"},
    ]),
    ("oob", [
        {"action": "oob"},
        {"action": "split", "at": "sni", "to": "end", "seq": "orig"},
        {"action": "drop"},
    ]),
    ("ipfrag", [
        {"action": "ipfrag", "pos": 32},
        {"action": "drop"},
    ]),
    ("ipfrag2", [
        {"action": "ipfrag2", "pos": 32},
        {"action": "drop"},
    ]),
    ("rstack", [
        {"action": "rstack", "ttl": 8},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": "patterns/tls_google.bin"},
        {"action": "drop"},
    ]),
    ("synack", [
        {"action": "synack", "ttl": 8},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": "patterns/tls_google.bin"},
        {"action": "drop"},
    ]),
    ("plain-pass", [
        {"action": "send_orig"},
    ]),
]


def main():
    print("Цель:", TARGET)
    print("без движка:", "OK" if tls_ok() else "заблокирован")
    print()
    saved = None
    if os.path.exists(CFG):
        with open(CFG, "r", encoding="utf-8") as f:
            saved = f.read()

    print("%-18s %-8s %s" % ("приём", "итог", "подробно"))
    print("-" * 44)
    good = 0
    for name, steps in CASES:
        ok, detail = test(name, steps)
        print("%-18s %-8s %s" % (name, "OK" if ok else "--", detail))
        if ok:
            good += 1
        time.sleep(0.4)

    if saved is not None:
        with open(CFG, "w", encoding="utf-8") as f:
            f.write(saved)
        print("\nисходные стратегии восстановлены")

    print("\nработают: %d из %d" % (good, len(CASES)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
