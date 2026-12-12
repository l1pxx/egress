"""
razpick.py — генератор и проверка стратегий обхода.

Как работает:
  1. Генерирует кандидатов (наборы параметров для движка).
  2. Запускает движок с каждым набором.
  3. Проверяет TLS к хостам сервисов, замеряет время.
  4. Считает покрытие: сколько хостов прошло.
  5. Результаты сохраняются в picked.json и могут быть применены.

Режимы:
  --fast   по одному главному хосту на сервис (~1.5 мин)
  --all    все хосты всех сервисов (~3.6 мин)
  --deep   расширенный набор стратегий (~20 мин)

Запуск из консоли:
    python razpick.py                 быстрый подбор по всем сервисам
    python razpick.py --all           все хосты
    python razpick.py --deep          расширенный перебор
    python razpick.py --only youtube  только один сервис
"""
import json
import os
import random
import socket
import ssl
import subprocess
import sys
import time

BASE = os.path.dirname(os.path.abspath(__file__))

# Внутри собранного exe (PyInstaller) модуль лежит во временной папке,
# а рабочие файлы — рядом с RAZBLOCK.exe. Поэтому путь к движку
# вычисляем так же, как в razapp.py.
if getattr(sys, "frozen", False):
    APP_DIR = os.path.dirname(sys.executable)
    RES_DIR = getattr(sys, "_MEIPASS", APP_DIR)
else:
    APP_DIR = BASE
    RES_DIR = BASE

ENGINE = os.path.join(APP_DIR, "razsplitcore.exe")
if not os.path.exists(ENGINE):
    _alt = os.path.join(RES_DIR, "razsplitcore.exe")
    if os.path.exists(_alt):
        ENGINE = _alt
PICKED = os.path.join(APP_DIR, "config", "picked.json")

# ---------------------------------------------------------------- сервисы
# name: (главный хост для быстрого режима, все хосты)
SERVICES = {
    "youtube":   ("www.youtube.com",    ["www.youtube.com", "i.ytimg.com", "youtubei.googleapis.com"]),
    "google":    ("www.google.com",     ["www.google.com", "www.gstatic.com"]),
    "telegram":  ("telegram.org",       ["telegram.org", "t.me"]),
    "facebook":  ("www.facebook.com",   ["www.facebook.com"]),
    "instagram": ("www.instagram.com",  ["www.instagram.com"]),
    "twitter":   ("twitter.com",        ["twitter.com", "x.com"]),
    "linkedin":  ("www.linkedin.com",   ["www.linkedin.com"]),
    "soundcloud": ("soundcloud.com",    ["soundcloud.com"]),
    "googlevideo": ("redirector.googlevideo.com", ["redirector.googlevideo.com"]),
}

# ---------------------------------------------------------------- кандидаты
PRIORITY = [
    ("midsld + ovl568 + fake",  ["--split-pos", "-2", "--seqovl", "568", "--mode", "1"]),
    ("midsld + ovl568",         ["--split-pos", "-2", "--seqovl", "568", "--mode", "1", "--no-fake"]),
    ("midsld split",            ["--split-pos", "-2", "--seqovl", "0", "--mode", "0", "--no-fake"]),
    ("sni split",               ["--split-pos", "-1", "--seqovl", "0", "--mode", "0", "--no-fake"]),
    ("sni + ovl568",            ["--split-pos", "-1", "--seqovl", "568", "--mode", "1"]),
    ("endhost split",           ["--split-pos", "-3", "--seqovl", "0", "--mode", "0", "--no-fake"]),
    ("pos1 split",              ["--split-pos", "1", "--seqovl", "0", "--mode", "0", "--no-fake"]),
    ("pos2 split",              ["--split-pos", "2", "--seqovl", "0", "--mode", "0", "--no-fake"]),
    ("midsld + ipid0",          ["--split-pos", "-2", "--seqovl", "568", "--mode", "1", "--ip-id-zero"]),
    ("fake ttl3 + ovl568",      ["--split-pos", "-2", "--seqovl", "568", "--mode", "1", "--fake-ttl", "3"]),
    ("fake cloudflare",         ["--split-pos", "-2", "--seqovl", "568", "--mode", "1",
                                 "--fake-sni", "cloudflare.com"]),
    ("fake ya.ru",              ["--split-pos", "-2", "--seqovl", "568", "--mode", "1",
                                 "--fake-sni", "ya.ru"]),
]

SPLIT_POS = ["-2", "-1", "-3", "1", "2", "3"]
SEQOVLS = [0, 100, 200, 300, 400, 568, 700]
MODES = ["0", "1"]
FAKE_TTLS = ["1", "3", "8", "64"]
FAKE_SNIS = ["www.google.com", "cloudflare.com", "ya.ru"]


def generate_deep(limit=60):
    """Случайные валидные комбинации параметров."""
    out, seen = [], set()
    random.seed()
    tries = 0
    while len(out) < limit and tries < limit * 10:
        tries += 1
        sp = random.choice(SPLIT_POS)
        ovl = random.choice(SEQOVLS)
        mode = random.choice(MODES)
        if ovl and mode != "1":
            mode = "1"
        use_fake = random.random() < 0.6
        ttl = random.choice(FAKE_TTLS)
        sni = random.choice(FAKE_SNIS)
        key = (sp, ovl, mode, use_fake, ttl, sni)
        if key in seen:
            continue
        seen.add(key)
        args = ["--split-pos", sp, "--seqovl", str(ovl), "--mode", mode]
        if not use_fake:
            args.append("--no-fake")
        else:
            args += ["--fake-ttl", ttl, "--fake-sni", sni]
        out.append(("split%s ovl%d %s" % (sp, ovl, "fake" if use_fake else "nofake"), args))
    return out


# ---------------------------------------------------------------- проба
def tls_probe(host, timeout=2.0):
    t0 = time.time()
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
        ctx = ssl.create_default_context()
        s = socket.create_connection((ip, 443), timeout=timeout)
        ss = ctx.wrap_socket(s, server_hostname=host)
        ss.close()
        return True, int((time.time() - t0) * 1000)
    except Exception:
        return False, int((time.time() - t0) * 1000)


def probe_many(hosts, timeout=2.0):
    """
    Проверяет несколько хостов ОДНОВРЕМЕННО.
    Так блокированные хосты не складывают свои таймауты.
    Возвращает {host: (ok, ms)}.
    """
    import threading
    out = {}
    lock = threading.Lock()

    def one(h):
        ok, ms = tls_probe(h, timeout)
        with lock:
            out[h] = (ok, ms)

    threads = [threading.Thread(target=one, args=(h,), daemon=True) for h in hosts]
    for t in threads:
        t.start()
    for t in threads:
        t.join(timeout=timeout + 2)
    return out


def start_engine(args):
    return subprocess.Popen([ENGINE] + args, cwd=APP_DIR,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            creationflags=subprocess.CREATE_NO_WINDOW)


def stop_engine(proc):
    if not proc:
        return
    try:
        proc.terminate()
        proc.wait(timeout=3)
    except Exception:
        try:
            proc.kill()
        except Exception:
            pass


def baseline_all(services):
    """Проверка без обхода: какие сервисы реально заблокированы."""
    out = {}
    for name, (main_host, _) in services.items():
        ok, ms = tls_probe(main_host)
        out[name] = {"ok": ok, "ms": ms, "host": main_host}
    return out


def pick_all(services=None, deep=False, callback=None, stop_flag=None):
    """
    Прогоняет кандидатов по всем сервисам.
    callback(phase, data) — phase = "engine"|"done"
    Возвращает {strategies: [...], baseline: {...}}
    """
    services = services or SERVICES
    cands = list(PRIORITY)
    if deep:
        cands += generate_deep(60)

    base = baseline_all(services)
    # проверяем только заблокированные сервисы
    targets = {n: h for n, (h, _) in services.items() if not base[n]["ok"]}
    if not targets:
        # всё работает без обхода — проверим всё равно, для полноты картины
        targets = {n: h for n, (h, _) in services.items()}

    results = []
    total = len(cands)

    for idx, (name, args) in enumerate(cands):
        if stop_flag and stop_flag():
            break
        proc = start_engine(args)
        time.sleep(1.3)
        if proc.poll() is not None:
            results.append({"name": name, "args": args, "passed": [], "failed": list(targets),
                            "score": 0, "avg_ms": 0})
            callback and callback("engine", {"idx": idx + 1, "total": total, "name": name,
                                             "passed": 0, "of": len(targets)})
            continue
        passed, failed, times = [], [], []
        try:
            if stop_flag and stop_flag():
                break
            # все сервисы проверяем параллельно — быстро
            res = probe_many(list(targets.values()), timeout=2.0)
            for svc, host in targets.items():
                ok, ms = res.get(host, (False, 0))
                if ok:
                    passed.append(svc)
                    times.append(ms)
                else:
                    failed.append(svc)
        finally:
            stop_engine(proc)

        score = len(passed)
        avg = int(sum(times) / len(times)) if times else 0
        results.append({
            "name": name, "args": args,
            "passed": passed, "failed": failed,
            "score": score, "avg_ms": avg,
        })
        if callback:
            callback("engine", {"idx": idx + 1, "total": total, "name": name,
                                "passed": score, "of": len(targets), "avg": avg})

    results.sort(key=lambda r: (-r["score"], r["avg_ms"] or 99999))
    return {"baseline": base, "strategies": results, "services": list(targets)}


# ---------------------------------------------------------------- сохранение
def save_results(data, path=PICKED):
    """Сохраняет результаты подбора + текущую лучшую стратегию."""
    best = next((r for r in data["strategies"] if r["score"] > 0), None)
    payload = {
        "saved_at": time.strftime("%Y-%m-%d %H:%M:%S"),
        "baseline": data["baseline"],
        "candidates": data["strategies"],
        "best": {
            "name": best["name"] if best else "",
            "args": best["args"] if best else [],
            "score": best["score"] if best else 0,
        } if best else None,
    }
    with open(path, "w", encoding="utf-8") as f:
        json.dump(payload, f, ensure_ascii=False, indent=2)
    return path


def load_saved(path=PICKED):
    try:
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return None


def pick_domain(host, deep=False, callback=None, stop_flag=None):
    """
    Подбирает приём для ОДНОГО домена.

    callback(phase, data), phase:
        "engine" — очередной кандидат проверен
        "done"   — готово

    Возвращает {"host": host, "strategies": [{"name","score","of","ms"}],
                "baseline": 0|1}
    """
    host = (host or "").strip().lower()
    if host.startswith("http://") or host.startswith("https://"):
        host = host.split("://", 1)[1]
    host = host.split("/")[0].split("?")[0].split(":")[0]
    if host.startswith("www."):
        host = host[4:]

    def phase(name, data=None):
        if callback:
            try:
                callback(name, data)
            except Exception:
                pass

    # базовый замер без обхода
    base_ok, base_ms = tls_probe(host, timeout=4.0)
    phase("baseline", {"host": host, "ok": base_ok})
    if base_ok:
        # уже работает — обход не нужен
        res = {"host": host, "baseline": 1,
               "strategies": [{"name": "не требуется (уже открыт)",
                               "score": 1, "of": 1, "ms": base_ms}]}
        phase("done", res)
        return res

    cands = list(PRIORITY)
    if deep:
        cands += generate_deep(60)

    results = []
    total = len(cands)
    for i, (name, args) in enumerate(cands, 1):
        if stop_flag is not None and stop_flag.is_set():
            break
        ok, ms = run_candidate(host, args, stop_flag=stop_flag)
        score = 1 if ok else 0
        results.append({"name": name, "score": score, "of": 1,
                        "ms": ms if ok else 0})
        phase("engine", {"idx": i, "total": total, "name": name,
                         "passed": score, "of": 1})

    results.sort(key=lambda r: (-r["score"], r["ms"] or 99999))
    res = {"host": host, "baseline": 0, "strategies": results}
    phase("done", res)
    return res


def run_candidate(host, args, stop_flag=None):
    """Запускает движок с указанными аргументами и проверяет один хост."""
    import subprocess
    if not os.path.exists(ENGINE):
        return False, 0
    proc = None
    try:
        proc = subprocess.Popen(
            [ENGINE] + list(args), cwd=APP_DIR,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=subprocess.CREATE_NO_WINDOW)
        time.sleep(0.9)
        if proc.poll() is not None:
            return False, 0
        ok, ms = tls_probe(host, timeout=4.0)
        return ok, ms
    except Exception:
        return False, 0
    finally:
        if proc is not None:
            try:
                proc.terminate()
                proc.wait(timeout=2)
            except Exception:
                try:
                    proc.kill()
                except Exception:
                    pass


def main():
    args = sys.argv[1:]
    deep = "--deep" in args
    only = None
    if "--only" in args:
        i = args.index("--only")
        if i + 1 < len(args):
            only = args[i + 1]

    services = SERVICES
    if only:
        if only not in SERVICES:
            print("неизвестный сервис:", only)
            return 1
        services = {only: SERVICES[only]}

    print("Сервисы:", ", ".join(services.keys()))
    print("Стратегий:", len(PRIORITY) + (60 if deep else 0))
    print()
    print("проверка без обхода:")
    base = baseline_all(services)
    for n, v in base.items():
        print("  %-12s %s" % (n, "OK" if v["ok"] else "БЛОКИРОВАН"))
    print()

    def cb(phase, d):
        if phase != "engine":
            return
        print("[%2d/%d] %-26s %d/%d %5d мс" % (
            d["idx"], d["total"], d["name"], d["passed"], d["of"], d.get("avg", 0)))

    data = pick_all(services, deep=deep, callback=cb)
    print()
    print("РЕЗУЛЬТАТ:")
    for r in data["strategies"][:10]:
        mark = "★" if r["score"] == len(data["services"]) else " "
        print("  %s %-26s %d/%d  %5d мс  %s" % (
            mark, r["name"], r["score"], len(data["services"]),
            r["avg_ms"], ",".join(r["passed"])))

    path = save_results(data)
    print()
    print("сохранено в", path)
    best = data["strategies"][0] if data["strategies"] else None
    if best and best["score"]:
        print("лучшая стратегия:", best["name"], best["args"])
    return 0


if __name__ == "__main__":
    sys.exit(main())

