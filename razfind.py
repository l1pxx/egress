"""
razfind.py — подбор рабочей стратегии для конкретного сервиса.

Прогоняет все приёмы движка по цели и показывает, что сработало.
Если ни один приём не помог — пробует комбинации из двух шагов.

Запуск (права администратора):
    python razfind.py discord.com
    python razfind.py telegram.org --deep
"""
import itertools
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

PAT_GOOGLE = "patterns/tls_google.bin"
PAT_4PDA = "patterns/tls_4pda.bin"
PAT_MAX = "patterns/tls_max.bin"


def tls_ok(host, timeout=5.0):
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
        ctx = ssl.create_default_context()
        s = socket.create_connection((ip, 443), timeout=timeout)
        ctx.wrap_socket(s, server_hostname=host).close()
        return True
    except Exception:
        return False


def probe_all(hosts, timeout=5.0):
    """Проверяет несколько хостов параллельно."""
    import threading
    out = {}
    lock = threading.Lock()

    def one(h):
        r = tls_ok(h, timeout)
        with lock:
            out[h] = r

    ts = [threading.Thread(target=one, args=(h,)) for h in hosts]
    for t in ts:
        t.start()
    for t in ts:
        t.join(timeout=timeout + 2)
    return out


def write_cfg(name, steps, items):
    data = {"strategies": [{"name": name, "description": "поиск", "items": items, "steps": steps}]}
    with open(CFG, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)


def run(name, steps, items, hosts):
    write_cfg(name, steps, items)
    p = subprocess.Popen([EXE], cwd=BASE,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                         creationflags=subprocess.CREATE_NO_WINDOW)
    time.sleep(1.5)
    if p.poll() is not None:
        return {}
    res = probe_all(hosts)
    try:
        p.terminate()
        p.wait(timeout=3)
    except Exception:
        p.kill()
    return res


# ---- наборы шагов ----
def base_steps():
    """Все базовые приёмы, которые имеет смысл пробовать."""
    bases = []
    # 1. основной рабочий приём
    bases.append(("split-midsld-568", [
        {"action": "ipid", "mode": "zero"},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_GOOGLE},
        {"action": "drop"}]))
    # 2. с фейком google
    bases.append(("split+fake", [
        {"action": "fake", "sni": "www.google.com", "ttl": 8},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_GOOGLE},
        {"action": "drop"}]))
    # 3. разрез без перекрытия
    bases.append(("split-plain", [
        {"action": "split", "at": "midsld", "to": "pos", "seq": "orig"},
        {"action": "split", "at": "midsld", "to": "end", "seq": "orig"},
        {"action": "drop"}]))
    # 4. disorder
    bases.append(("disorder", [
        {"action": "disorder", "at": "midsld"}, {"action": "drop"}]))
    # 5. multidisorder
    bases.append(("multidisorder-4", [
        {"action": "multidisorder", "parts": 4}, {"action": "drop"}]))
    # 6. rstack + разрез
    bases.append(("rstack+split", [
        {"action": "rstack", "ttl": 8},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_GOOGLE},
        {"action": "drop"}]))
    # 7. synack + разрез
    bases.append(("synack+split", [
        {"action": "synack", "ttl": 8},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_GOOGLE},
        {"action": "drop"}]))
    # 8. другой паттерн
    bases.append(("split-4pda", [
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_4PDA},
        {"action": "drop"}]))
    bases.append(("split-max", [
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_MAX},
        {"action": "drop"}]))
    # 9. oob + разрез
    bases.append(("oob+split", [
        {"action": "oob"},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_GOOGLE},
        {"action": "drop"}]))
    # 10. tamper + разрез
    bases.append(("tamper+split", [
        {"action": "tamper", "tamper": "random"},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_GOOGLE},
        {"action": "drop"}]))
    # 11. ipfrag + разрез
    bases.append(("ipfrag+split", [
        {"action": "ipfrag", "pos": 32},
        {"action": "split", "at": "midsld", "to": "pos", "seq": "minus",
         "seqovl": 568, "pattern": PAT_GOOGLE},
        {"action": "drop"}]))
    # 12. hostfakesplit
    bases.append(("hostfakesplit", [
        {"action": "hostfakesplit", "sni": "www.google.com", "ttl": 8},
        {"action": "drop"}]))
    return bases


def split_variants():
    """Разные позиции и размеры перекрытия."""
    out = []
    for at in ["sni", "midsld", "endhost", "1", "2"]:
        for ovl in [0, 100, 200, 568, 700]:
            for pat, pname in [(PAT_GOOGLE, "g"), (PAT_4PDA, "4"), (PAT_MAX, "m")]:
                if ovl == 0 and pname != "g":
                    continue
                steps = [{"action": "split", "at": at, "to": "pos",
                          "seq": "minus" if ovl else "orig",
                          "seqovl": ovl, "pattern": pat},
                         {"action": "drop"}]
                out.append(("split-%s-ovl%d-%s" % (at, ovl, pname), steps))
    return out


def main():
    if len(sys.argv) < 2:
        print("укажите хост: python razfind.py discord.com")
        return 1
    host = sys.argv[1]
    deep = "--deep" in sys.argv
    hosts = [host]
    if host == "discord.com":
        hosts = ["discord.com", "gateway.discord.gg", "cdn.discordapp.com"]
    elif host == "telegram.org":
        hosts = ["telegram.org", "t.me"]
    elif host == "instagram":
        hosts = ["www.instagram.com", "i.instagram.com"]

    print("Цели:", ", ".join(hosts))
    base = probe_all(hosts)
    print("без обхода:", sum(base.values()), "/", len(hosts))
    if all(base.values()):
        print("уже работает, обход не нужен")
        return 0
    print()

    saved = None
    if os.path.exists(CFG):
        with open(CFG, "r", encoding="utf-8") as f:
            saved = f.read()

    # временный список доменов
    tmp_list = "hosts-find.txt"
    with open(os.path.join(BASE, "lists", tmp_list), "w", encoding="utf-8") as f:
        for h in hosts:
            f.write(h + "\n")

    cases = base_steps()
    if deep:
        cases += split_variants()

    found = []
    try:
        for i, (name, steps) in enumerate(cases, 1):
            res = run(name, steps, tmp_list, hosts)
            n = sum(1 for v in res.values() if v)
            mark = "★" if n == len(hosts) else " "
            print("[%2d/%d] %s %-24s %d/%d" % (i, len(cases), mark, name, n, len(hosts)))
            if n > 0:
                found.append((name, steps, n))
            if n == len(hosts):
                break
    finally:
        if saved is not None:
            with open(CFG, "w", encoding="utf-8") as f:
                f.write(saved)
        try:
            os.remove(os.path.join(BASE, "lists", tmp_list))
        except OSError:
            pass

    print()
    if found:
        print("НАЙДЕНО:")
        for name, _steps, n in found:
            print("  %-24s %d/%d" % (name, n, len(hosts)))
        best = max(found, key=lambda x: x[2])
        print("\nлучшая:", best[0])
        print(json.dumps(best[1], ensure_ascii=False, indent=2))
    else:
        print("ни один приём не прошёл")
    return 0


if __name__ == "__main__":
    sys.exit(main())
