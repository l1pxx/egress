"""
razapp.py — приложение RAZBLOCK (WebView2 + HTML интерфейс).

Интерфейс в ui/index.html, связь с движком через API-класс.
Все вызовы — из JavaScript через window.pywebview.api.

Запуск:
    python razapp.py
    (для работы движка нужны права администратора)
"""
import json
import os
import queue
import re
import socket
import ssl
import subprocess
import sys
import threading
import time

import webview

# приложение лежит в app/, данные — в корне проекта
BASE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# чтобы пакеты app/net/system находились при запуске из любого места
if BASE not in sys.path:
    sys.path.insert(0, BASE)

from app import raztray
from system import razhosts
from system import razcerts
from system import razenv

# В собранном PyInstaller exe файлы распаковываются в sys._MEIPASS,
# а рабочие данные (списки, конфиги) лежат рядом с exe.
if getattr(sys, "frozen", False):
    APP_DIR = os.path.dirname(sys.executable)      # рядом с RAZBLOCK.exe
    RES_DIR = getattr(sys, "_MEIPASS", APP_DIR)    # распакованные ресурсы
else:
    APP_DIR = BASE
    RES_DIR = BASE

EXE = os.path.join(APP_DIR, "razsplitcore.exe")
CONFIG = os.path.join(APP_DIR, "config", "profiles.json")
LISTS = os.path.join(APP_DIR, "lists")
# интерфейс ищем и в распакованных ресурсах, и рядом с exe
_ui_candidates = [
    os.path.join(RES_DIR, "ui", "index.html"),
    os.path.join(APP_DIR, "ui", "index.html"),
]
UI = next((p for p in _ui_candidates if os.path.exists(p)), _ui_candidates[0])

sys.path.insert(0, APP_DIR)
sys.path.insert(0, RES_DIR)
try:
    from net import razcheck
except ImportError:
    razcheck = None
try:
    from net import razpick
except ImportError:
    razpick = None

# ------------------------------------------------------------ журнал в файл
LOG_PATH = os.path.join(APP_DIR, "logs", "app.log")


def log_to_file(msg):
    """Пишет строку в logs/app.log — чтобы видеть ошибки, если окно не показало."""
    try:
        os.makedirs(os.path.dirname(LOG_PATH), exist_ok=True)
        with open(LOG_PATH, "a", encoding="utf-8") as f:
            f.write("%s  %s\n" % (time.strftime("%H:%M:%S"), msg))
    except Exception:
        pass


def check_tls(host, timeout=3.0):
    """Быстрая проверка: устанавливается ли TLS к хосту."""
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
        ctx = ssl.create_default_context()
        s = socket.create_connection((ip, 443), timeout=timeout)
        ss = ctx.wrap_socket(s, server_hostname=host)
        ss.close()
        return True
    except Exception:
        return False


def read_profiles():
    try:
        with open(CONFIG, "r", encoding="utf-8") as f:
            txt = f.read()
        clean = "\n".join(l for l in txt.splitlines()
                          if not l.strip().startswith("#"))
        return json.loads(clean)
    except Exception:
        return {"active": "youtube", "profiles": {}}


def write_active(name):
    try:
        with open(CONFIG, "r", encoding="utf-8") as f:
            txt = f.read()
        clean = "\n".join(l for l in txt.splitlines()
                          if not l.strip().startswith("#"))
        data = json.loads(clean)
        data["active"] = name
        with open(CONFIG, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=2)
    except Exception:
        pass


def count_lines(path):
    try:
        with open(path, "r", encoding="utf-8", errors="ignore") as f:
            return sum(1 for l in f if l.strip() and not l.strip().startswith("#"))
    except OSError:
        return 0


def _steps_for_setup(name):
    """Превращает имя приёма из подбора в список шагов стратегии."""
    n = (name or "").lower()
    steps = []
    if "fake" in n:
        steps.append({"action": "fake", "sni": "www.google.com", "ttl": 8})
    if "ipid" in n or "ip_id" in n:
        steps.append({"action": "ipid", "mode": "zero"})

    if "disorder" in n:
        steps.append({"action": "disorder", "at": "midsld"})
    elif "multi" in n:
        steps.append({"action": "multidisorder", "parts": 4})
    elif "endhost" in n:
        steps.append({"action": "split", "at": "endhost", "to": "pos",
                      "seq": "orig"})
    elif "sni" in n:
        steps.append({"action": "split", "at": "sni", "to": "pos",
                      "seq": "orig"})
    elif "pos1" in n:
        steps.append({"action": "split", "at": "1", "to": "pos", "seq": "orig"})
    elif "pos2" in n:
        steps.append({"action": "split", "at": "2", "to": "pos", "seq": "orig"})
    else:
        ovl = 568
        m = re.search(r"ovl(\d+)", n)
        if m:
            ovl = int(m.group(1))
        steps.append({"action": "split", "at": "midsld", "to": "pos",
                      "seq": "minus" if ovl else "orig",
                      "seqovl": ovl,
                      "pattern": "patterns/tls_google.bin"})

    steps.append({"action": "drop"})
    return steps


class Api:
    def __init__(self):
        self._tray = None
        self.proc = None
        self.queue = queue.Queue()
        self.conn = 0
        self.started = None
        self._win = None          # окно: приватное, чтобы pywebview не обходил его
        self._pick_proc = None
        self._pick_stop = False
        self._pick_results = None
        self.lock = threading.Lock()

    # ---------------------------------------------------------- данные
    def get_profiles(self):
        return read_profiles()

    def get_strategies(self):
        """
        Стратегии из папки config/strategies/ — каждая в своём файле.
        Именно они работают на деле.
        """
        sdir = os.path.join(APP_DIR, "config", "strategies")
        if not os.path.isdir(sdir):
            # старый вариант: один файл
            return self._get_strategies_legacy()

        out = []
        total = 0
        try:
            names = sorted(os.listdir(sdir))
        except OSError:
            names = []
        for fn in names:
            if not fn.endswith(".json"):
                continue
            path = os.path.join(sdir, fn)
            try:
                with open(path, "r", encoding="utf-8") as f:
                    txt = f.read()
                clean = "\n".join(l for l in txt.splitlines()
                                  if not l.strip().startswith("#"))
                data = json.loads(clean)
            except Exception:
                continue

            items = data.get("items", "")
            match = data.get("match", "hosts")
            domains = []
            if items and match != "all":
                try:
                    with open(os.path.join(APP_DIR, "lists", items),
                              "r", encoding="utf-8") as f:
                        for line in f:
                            line = line.split("#")[0].strip()
                            if line:
                                domains.append(line)
                except OSError:
                    pass
            total += len(domains)

            steps = []
            for sp in data.get("steps", []):
                a = sp.get("action", "")
                if a == "split":
                    t = "split @%s" % sp.get("at", "midsld")
                    if sp.get("seqovl"):
                        t += " ovl=%s" % sp["seqovl"]
                elif a in ("fake", "fakeknown"):
                    t = "%s %s" % (a, sp.get("sni", ""))
                else:
                    t = a
                steps.append(t)

            out.append({
                "file": fn,
                "name": data.get("name", fn),
                "description": data.get("description", ""),
                "match": match,
                "items": items,
                "domains": len(domains),
                "sample": domains[:6],
                "priority": data.get("priority", 100),
                "enabled": data.get("enabled", True),
                "steps": steps,
            })

        # порядок применения: сначала большой приоритет
        out.sort(key=lambda s: -s["priority"])
        return {"strategies": out, "total_domains": total,
                "folder": "config/strategies"}

    def _get_strategies_legacy(self):
        path = os.path.join(APP_DIR, "config", "strategies.json")
        try:
            with open(path, "r", encoding="utf-8") as f:
                txt = f.read()
        except OSError:
            return {"strategies": [], "total_domains": 0, "folder": ""}
        clean = "\n".join(l for l in txt.splitlines()
                          if not l.strip().startswith("#"))
        try:
            data = json.loads(clean)
        except Exception:
            return {"strategies": [], "total_domains": 0, "folder": ""}
        out = []
        for st in data.get("strategies", []):
            out.append({
                "file": "-", "name": st.get("name", ""),
                "description": st.get("description", ""),
                "match": st.get("match", "hosts"),
                "items": st.get("items", ""), "domains": 0,
                "sample": [], "priority": st.get("priority", 100),
                "enabled": st.get("enabled", True),
                "steps": [s.get("action", "") for s in st.get("steps", [])],
            })
        return {"strategies": out, "total_domains": 0, "folder": "config/strategies.json"}

    def set_profile(self, name):
        write_active(name)
        return True

    def get_groups(self):
        """Правила по группам из config/groups.json + их домены из lists/."""
        path = os.path.join(APP_DIR, "config", "groups.json")
        try:
            with open(path, "r", encoding="utf-8") as f:
                txt = f.read()
        except OSError:
            return {"groups": [], "total_domains": 0}
        clean = "\n".join(l for l in txt.splitlines()
                          if not l.strip().startswith("#"))
        try:
            data = json.loads(clean)
        except Exception:
            return {"groups": [], "total_domains": 0}

        out = []
        total = 0
        for g in data.get("groups", []):
            domains = []
            hf = g.get("hosts") or ""
            if hf:
                p = os.path.join(LISTS, hf)
                try:
                    with open(p, "r", encoding="utf-8", errors="ignore") as f:
                        for line in f:
                            line = line.split("#")[0].strip()
                            if line:
                                domains.append(line)
                except OSError:
                    pass
            total += len(domains)
            out.append({
                "name": g.get("name", ""),
                "description": g.get("description", ""),
                "enabled": g.get("enabled", True),
                "hosts": hf,
                "domains": domains,
                "split_pos": g.get("split_pos", ""),
                "seqovl": g.get("seqovl", ""),
                "mode": g.get("mode", ""),
                "fake": g.get("fake", False),
                "fake_sni": g.get("fake_sni", ""),
                "fake_ttl": g.get("fake_ttl", ""),
            })
        return {"groups": out, "total_domains": total}

    def get_lists(self):
        files, totals = [], {"hosts": 0, "ipsets": 0, "excluded": 0}
        try:
            for name in sorted(os.listdir(LISTS)):
                if not name.endswith(".txt"):
                    continue
                path = os.path.join(LISTS, name)
                c = count_lines(path)
                if "exclude" in name:
                    kind = "исключение"
                    totals["excluded"] += c
                elif name.startswith("hosts"):
                    kind = "домены"
                    totals["hosts"] += c
                elif name.startswith("ipset"):
                    kind = "подсети"
                    totals["ipsets"] += c
                else:
                    kind = "прочее"
                files.append({"name": name, "kind": kind, "count": c})
        except OSError:
            pass
        return {"files": files, "totals": totals}

    def open_list(self, name):
        path = os.path.join(LISTS, name)
        if os.path.exists(path):
            try:
                os.startfile(path)
                return True
            except OSError:
                return False
        return False

    # ---------------------------------------------------------- движок
    def start_engine(self, profile=None):
        """
        Запускает движок.

        Профиль не нужен: движок сам выбирает стратегию по домену
        из config/strategies/. Параметр profile оставлен для совместимости.
        """
        if self.proc:
            return True
        if not os.path.exists(EXE):
            return False
        args = [EXE, "--verbose"]
        try:
            self.proc = subprocess.Popen(
                args, cwd=APP_DIR,
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                text=True, bufsize=1,
                creationflags=subprocess.CREATE_NO_WINDOW)
        except Exception:
            self.proc = None
            return False
        self.conn = 0
        self.started = time.time()
        threading.Thread(target=self._reader, daemon=True).start()
        self._push_status(True)
        return True

    def stop_engine(self):
        p = self.proc
        if not p:
            return True
        try:
            p.terminate()
            p.wait(timeout=3)
        except Exception:
            try:
                p.kill()
            except Exception:
                pass
        self.proc = None
        self._push_status(False)
        return True

    def _reader(self):
        p = self.proc
        if not p:
            return
        try:
            for line in p.stdout:
                line = line.rstrip()
                if not line:
                    continue
                if "SNI=" in line:
                    self.conn += 1
                    self._push_line(line, "t-sni")
                    self._push_stats()
                elif "голос:" in line or "QUIC" in line:
                    # игровой и голосовой UDP — отдельный цвет,
                    # иначе кажется, что движок их не видит
                    self.conn += 1
                    self._push_line(line, "t-udp")
                    self._push_stats()
                elif "failed" in line.lower() or "ошиб" in line.lower():
                    self._push_line(line, "t-err")
                elif "ВНИМАНИЕ" in line:
                    self._push_line(line, "t-warn")
                else:
                    self._push_line(line, "t-sys")
        except Exception:
            pass
        finally:
            if self.proc is p:
                self.proc = None
                self._push_status(False)

    # ---------------------------------------------------------- JS-мост
    def _js(self, code):
        w = self._win
        if not w:
            return
        try:
            w.evaluate_js(code)
        except Exception as e:
            log_to_file("js error: %s" % e)

    def _push_line(self, text, cls):
        self._js("addLog(%s, %s);" % (json.dumps(text), json.dumps(cls)))

    def _push_status(self, on):
        self._js("setStatus(%s);" % ("true" if on else "false"))
        # иконка в трее меняет цвет вместе с состоянием
        if self._tray is not None:
            try:
                self._tray.set_active(bool(on))
            except Exception:
                pass

    def _push_stats(self):
        up = 0
        if self.started and self.proc:
            up = int(time.time() - self.started)
        self._js("setStats(%d, '%d:%02d');" % (self.conn, up // 60, up % 60))

    # ---------------------------------------------------------- проверка
    def run_check(self):
        if razcheck is None:
            self._js("setCheckSummary('razcheck.py не найден');")
            return False
        if self.proc:
            self._js("setCheckSummary('остановите движок перед проверкой');")
            return False

        def work():
            counts = {"OK": 0, "SNI": 0, "IP": 0, "DNS": 0, "ERR": 0}

            def cb(host, st, det):
                counts[st] = counts.get(st, 0) + 1
                self._js("addCheckRow(%s,%s,%s);" % (
                    json.dumps(host), json.dumps(st), json.dumps(det or "")))

            razcheck.check_all(cb)
            self._js("setCheckSummary(%s);" % json.dumps(
                "доступно %d · по имени %d · по адресу %d · DNS %d"
                % (counts["OK"], counts["SNI"], counts["IP"], counts["DNS"])))

        threading.Thread(target=work, daemon=True).start()
        return True

    # ---------------------------------------------------------- окно
    def get_window_pos(self):
        w = self._win
        if not w:
            return None
        try:
            return {"x": int(w.x), "y": int(w.y)}
        except Exception:
            return None

    def move_window(self, x, y):
        w = self._win
        if not w:
            return False
        try:
            w.move(int(x), int(y))
            return True
        except Exception:
            return False

    def get_window_geometry(self):
        """Положение и размер окна одним вызовом."""
        w = self._win
        if not w:
            return None
        try:
            return {"x": int(w.x), "y": int(w.y),
                    "width": int(w.width), "height": int(w.height)}
        except Exception:
            return None

    def set_window_geometry(self, x, y, width, height):
        """Перемещает и меняет размер одним действием."""
        w = self._win
        if not w:
            return False
        try:
            w.resize(int(width), int(height))
            w.move(int(x), int(y))
            return True
        except Exception:
            return False

    def get_window_size(self):
        w = self._win
        if not w:
            return None
        try:
            return {"width": int(w.width), "height": int(w.height)}
        except Exception:
            return None

    def resize_window(self, width, height):
        w = self._win
        if not w:
            return False
        try:
            w.resize(int(width), int(height))
            return True
        except Exception:
            return False

    def maximize_window(self):
        w = self._win
        if not w:
            return False
        try:
            w.toggle_fullscreen()
            return True
        except Exception:
            try:
                w.maximize()
                return True
            except Exception:
                return False

    def minimize_window(self):
        w = self._win
        if w:
            try:
                w.minimize()
            except Exception:
                pass
        return True

    def close_window(self):
        self.stop_engine()
        w = self._win
        if w:
            try:
                w.destroy()
            except Exception:
                pass
        return True

    # ---------------------------------------------------------- подбор
    def get_services(self):
        """Список сервисов для подбора + какие из них сейчас заблокированы."""
        if razpick is None:
            return {"services": []}
        out = []
        for name, (host, _) in razpick.SERVICES.items():
            try:
                ok = check_tls(host, timeout=2.5)
            except Exception:
                ok = False
            out.append({"name": name, "host": host, "blocked": not ok})
        # заблокированные первыми — с ними и работа
        out.sort(key=lambda s: (not s["blocked"], s["name"]))
        return {"services": out}

    def pick_start(self, deep=False, services=None, host=None):
        """
        Запускает подбор.
        Если задан host — подбор для одного домена.
        Иначе — по списку сервисов (старый режим).
        """
        if host:
            return self._pick_start_host(host, deep)
        if self._pick_proc is not None:
            return False
        if razpick is None:
            log_to_file("pick_start: модуль razpick недоступен")
            self._js("pickPhase('модуль подбора не найден (razpick.py)');")
            self._js("pickDone();")
            return False
        if self.proc:
            self._js("pickPhase('остановите движок перед подбором');")
            return False
        self._pick_stop = False
        self._pick_results = []
        self._pick_event = None

        # только выбранные сервисы
        if services:
            subset = {k: v for k, v in razpick.SERVICES.items() if k in services}
            if not subset:
                self._js("pickDone();")
                return False
        else:
            subset = None
        log_to_file("подбор запущен, deep=%s, сервисы=%s" % (deep, services))

        def work():
            try:
                def cb(phase, d):
                    if phase == "engine":
                        self._js("pickProgress(%s);" % json.dumps(d, ensure_ascii=False))
                data = razpick.pick_all(services=subset, deep=bool(deep),
                                        callback=cb,
                                        stop_flag=lambda: self._pick_stop)
                self._pick_results = data
                log_to_file("подбор завершён: стратегий=%d" % len(data["strategies"]))
                # результат кладём в файл, чтобы не гонять большой JSON через JS
                picked_path = os.path.join(APP_DIR, "config", "picked.json")
                try:
                    razpick.save_results(data, picked_path)
                except Exception as e:
                    log_to_file("save picked: %s" % e)
                self._js("pickDone();")
            except Exception as e:
                import traceback
                detail = traceback.format_exc()
                log_to_file("подбор упал: %s\n%s" % (e, detail))
                self._push_line("подбор упал: %s" % e, "t-err")
                self._js("pickPhase(%s);" % json.dumps("ошибка: %s" % e))
                self._js("pickDone();")
            finally:
                self._pick_proc = None

        self._js("pickPhase('проверка без обхода…');")
        self._pick_proc = threading.Thread(target=work, daemon=True)
        self._pick_proc.start()
        return True

    def pick_stop(self):
        """Останавливает подбор: ставим флаг и взводим Event."""
        self._pick_stop = True
        ev = getattr(self, "_pick_event", None)
        if ev is not None:
            try:
                ev.set()
            except Exception:
                pass
        log_to_file("подбор остановлен пользователем")
        return True

    def pick_results(self):
        """Результаты последнего подбора — их забирает JS."""
        data = self._pick_results
        if not data:
            return []
        # може�� быть список (подбор по домену) или словарь (по сервисам)
        if isinstance(data, list):
            return data
        if isinstance(data, dict):
            return data.get("strategies", [])
        return []

    def pick_save(self):
        """Сохраняет результаты подбора в config/picked.json."""
        data = self._pick_results
        if not data:
            return False
        if isinstance(data, dict):
            items = data.get("strategies", [])
            baseline = data.get("baseline", 0)
        else:
            items = data
            baseline = 0
        if not items:
            return False
        try:
            best = None
            for r in items:
                if (r.get("score") or 0) > 0:
                    best = r
                    break
            payload = {
                "saved_at": time.strftime("%Y-%m-%d %H:%M:%S"),
                "baseline": baseline,
                "candidates": items,
                "best": {
                    "name": best.get("name", ""),
                    "score": best.get("score", 0),
                } if best else None,
            }
            path = os.path.join(APP_DIR, "config", "picked.json")
            with open(path, "w", encoding="utf-8") as f:
                json.dump(payload, f, ensure_ascii=False, indent=2)
            log_to_file("результаты подбора сохранены: %d приёмов" % len(items))
            return True
        except Exception as e:
            log_to_file("ошибка сохранения: %s" % e)
            return False

    def apply_strategy(self, args):
        """Применяет выбранные параметры: перезапускает движок с ними."""
        args = list(args or [])
        if not args:
            return False
        self.stop_engine()
        time.sleep(0.3)
        try:
            self.proc = subprocess.Popen(
                [EXE] + args, cwd=APP_DIR,
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                text=True, bufsize=1,
                creationflags=subprocess.CREATE_NO_WINDOW)
        except Exception:
            self.proc = None
            return False
        self.conn = 0
        self.started = time.time()
        threading.Thread(target=self._reader, daemon=True).start()
        self._push_status(True)
        return True

    def get_picked(self):
        """Ранее сохранённые результаты подбора."""
        try:
            with open(os.path.join(APP_DIR, "config", "picked.json"), "r", encoding="utf-8") as f:
                return json.load(f)
        except Exception:
            return None


    def _pick_start_host(self, host, deep=False):
        """Подбор для одного домена."""
        if self._pick_proc is not None:
            return False
        if razpick is None:
            log_to_file("pick_start: razpick недоступен")
            self._js("pickPhase('модуль подбора не найден');")
            self._js("pickDone();")
            return False
        if self.proc:
            self._js("pickPhase('остановите движок перед подбором');")
            return False
        if not hasattr(razpick, "pick_domain"):
            self._js("pickPhase('подбор по домену не поддерживается');")
            self._js("pickDone();")
            return False

        self._pick_stop = False
        self._pick_results = []
        log_to_file("подбор по домену: %s deep=%s" % (host, deep))

        def work():
            try:
                import threading
                stop = threading.Event()
                self._pick_event = stop

                def cb(phase, d):
                    if phase == "engine":
                        self._js("pickProgress(%s);" % json.dumps(d, ensure_ascii=False))
                    elif phase == "baseline":
                        ok = "доступен" if d.get("ok") else "заблокирован"
                        self._js("pickPhase(%s);" % json.dumps("без обхода: " + ok,
                                                              ensure_ascii=False))
                    elif phase == "done":
                        self._pick_results = (d or {}).get("strategies", [])
                        self._js("pickDone();")

                res = razpick.pick_domain(host, deep=bool(deep),
                                          callback=cb, stop_flag=stop)
                self._pick_results = (res or {}).get("strategies", [])
                self._js("pickDone();")
                log_to_file("подбор завершён: %d приёмов" % len(self._pick_results))
            except Exception as e:
                log_to_file("pick_start_host: %s" % e)
                self._js("pickDone();")
            finally:
                self._pick_proc = None
                self._pick_event = None

        import threading as _th
        self._pick_proc = _th.Thread(target=work, daemon=True)
        self._pick_proc.start()
        return True

    def pick_apply(self, host, name):
        """
        Применяет найденный приём к домену:
        создаёт файл стратегии в config/strategies/.
        """
        try:
            name = (name or "").strip()
            host = (host or "").strip().lower()
            if not name or not host:
                return {"ok": False, "error": "нужны домен и приём"}

            # приём -> шаги
            steps = _steps_for_setup(name)
            if not steps:
                return {"ok": False, "error": "неизвестный приём: " + name}

            # имя файла: безопасное
            safe = re.sub(r"[^a-z0-9.-]+", "-", host).strip("-")
            fname = "99-custom-%s.json" % safe

            # домены: свой список
            listname = "hosts-custom-%s.txt" % safe
            lpath = os.path.join(APP_DIR, "lists", listname)
            os.makedirs(os.path.dirname(lpath), exist_ok=True)
            with open(lpath, "w", encoding="utf-8") as f:
                f.write(host + "\n")

            data = {
                "name": "custom-%s" % host,
                "description": "подобрано автоматически для %s: %s" % (host, name),
                "match": "hosts",
                "items": listname,
                "enabled": True,
                "priority": 200,
                "steps": steps,
            }
            spath = os.path.join(APP_DIR, "config", "strategies", fname)
            os.makedirs(os.path.dirname(spath), exist_ok=True)
            with open(spath, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=2)

            log_to_file("стратегия создана: %s -> %s" % (host, fname))
            return {"ok": True, "file": fname}
        except Exception as e:
            log_to_file("pick_apply: %s" % e)
            return {"ok": False, "error": str(e)[:160]}




    # ---------------------------------------------------------- диагностика
    def env_check(self):
        """Проверяет окружение: что мешает обходу."""
        try:
            results = razenv.run_all(fix=True)
            log_to_file("диагностика: %d проблем" % sum(1 for r in results if not r["ok"]))
            return {"ok": True, "items": results}
        except Exception as e:
            return {"ok": False, "items": [], "error": str(e)[:160]}

    # ---------------------------------------------------------- сертификаты
    def certs_status(self):
        """Состояние промежуточных сертификатов."""
        try:
            return {"ok": True, "items": razcerts.status(APP_DIR)}
        except Exception as e:
            return {"ok": False, "items": [], "error": str(e)[:160]}

    def certs_install(self):
        """Ставит недостающие сертификаты."""
        try:
            r = razcerts.ensure(APP_DIR)
            log_to_file("сертификаты: установлено %d, уже было %d, ошибок %d"
                        % (len(r.get("installed", [])), r.get("already", 0),
                           len(r.get("failed", []))))
            return r
        except Exception as e:
            return {"ok": False, "installed": [], "failed": [str(e)[:160]]}

    # ---------------------------------------------------------- hosts
    def hosts_status(self):
        """Проверяет, есть ли записи RAZBLOCK в системном hosts."""
        try:
            return razhosts.status(APP_DIR)
        except Exception as e:
            return {"present": False, "count": 0, "rules": [],
                    "error": str(e)[:120]}

    def hosts_apply(self):
        """Добавляет записи из config/hosts-fix.txt в системный hosts."""
        try:
            r = razhosts.apply(APP_DIR)
            log_to_file("hosts: добавлено %s (%s)" % (r.get("added"), r.get("error", "")))
            return r
        except Exception as e:
            return {"ok": False, "error": str(e)[:160]}

    def hosts_remove(self):
        """Убирает записи RAZBLOCK из системного hosts."""
        try:
            r = razhosts.remove(APP_DIR)
            log_to_file("hosts: удалено (%s)" % r.get("error", ""))
            return r
        except Exception as e:
            return {"ok": False, "error": str(e)[:160]}

    # ---------------------------------------------------------- настройки
    def get_settings(self):
        """Текущие настройки движка из config/engine.json."""
        try:
            from system import razsettings
            data = razsettings.load(APP_DIR)
            return {"ok": True, "settings": data,
                    "ports_text": razsettings.ports_text(data)}
        except Exception as e:
            return {"ok": False, "error": str(e)[:160]}

    def save_settings(self, data):
        """Сохраняет настройки движка. Применяются при следующем старте."""
        try:
            from system import razsettings
            ok, err = razsettings.save(APP_DIR, data)
            log_to_file("настройки сохранены: %s" % ("да" if ok else err))
            return {"ok": ok, "error": err}
        except Exception as e:
            return {"ok": False, "error": str(e)[:160]}

    def save_voice_ports(self, ports):
        """Меняет список голосовых UDP-портов: [[from, to], ...]"""
        try:
            from system import razsettings
            ok, err = razsettings.save_ports(APP_DIR, ports)
            log_to_file("голосовые порты: %s" % ("обновлены" if ok else err))
            return {"ok": ok, "error": err}
        except Exception as e:
            return {"ok": False, "error": str(e)[:160]}

    # ---------------------------------------------------------- фейковый SNI
    def set_fake_sni(self, sni):
        """Меняет fake_sni в текущем профиле config/profiles.json."""
        try:
            with open(CONFIG, "r", encoding="utf-8") as f:
                txt = f.read()
            clean = "\n".join(l for l in txt.splitlines()
                              if not l.strip().startswith("#"))
            data = json.loads(clean)
            active = data.get("active", "youtube")
            prof = data.get("profiles", {}).get(active)
            if prof is None:
                return False
            prof["fake_sni"] = sni
            with open(CONFIG, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=2)
            log_to_file("fake_sni -> %s" % sni)
            return True
        except Exception as e:
            log_to_file("set_fake_sni: %s" % e)
            return False

    def check_fake(self, sni, attempts=5):
        """Проверяет стабильность фейкового SNI: запускает движок и меряет успех."""
        if self.proc:
            return {"ok": 0, "total": 0, "error": "остановите движок"}
        try:
            args = [EXE, "--split-pos", "-2", "--seqovl", "568", "--mode", "1",
                    "--fake-sni", sni]
            p = subprocess.Popen(args, cwd=APP_DIR,
                                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                 creationflags=subprocess.CREATE_NO_WINDOW)
            time.sleep(1.4)
            ok = 0
            for _ in range(attempts):
                if check_tls("www.youtube.com", timeout=4):
                    ok += 1
                time.sleep(0.25)
            try:
                p.terminate()
                p.wait(timeout=3)
            except Exception:
                try:
                    p.kill()
                except Exception:
                    pass
            log_to_file("check_fake %s: %d/%d" % (sni, ok, attempts))
            return {"ok": ok, "total": attempts}
        except Exception as e:
            log_to_file("check_fake error: %s" % e)
            return {"ok": 0, "total": 0, "error": str(e)[:120]}

    # ---------------------------------------------------------- автозапуск
    def get_autostart(self):
        try:
            from system import razautostart
            enabled, info = razautostart.status()
            return {"enabled": enabled, "error": "" if enabled else info[:120]}
        except Exception as e:
            return {"enabled": False, "error": str(e)[:120]}

    def set_autostart(self, on):
        try:
            from system import razautostart
            if on:
                ok, msg = razautostart.register(exe_path=sys.executable
                                                if getattr(sys, "frozen", False) else None,
                                                silent=True)
            else:
                ok, msg = razautostart.unregister()
            log_to_file("автозапуск %s: %s" % ("вкл" if on else "выкл", msg))
            return {"ok": ok, "error": "" if ok else msg}
        except Exception as e:
            return {"ok": False, "error": str(e)[:160]}

    def hide_window(self):
        """Свернуть в трей: окно скрыто, иконка у часов, движок работает."""
        w = self._win
        if not w:
            return False
        try:
            w.hide()
            self._ensure_tray()
            log_to_file("окно свёрнуто в трей")
            return True
        except Exception as e:
            log_to_file("hide_window: %s" % e)
            return False

    def _ensure_tray(self):
        """Создаёт иконку в трее, если её ещё нет."""
        if self._tray is not None:
            self._tray.set_active(bool(self.proc))
            return
        try:
            self._tray = raztray.Tray(
                title="RAZBLOCK",
                on_show=self.show_window,
                on_toggle=self.toggle_engine,
                on_exit=self.quit_app,
                active=bool(self.proc))
            self._tray.start()
            log_to_file("иконка в трее создана")
        except Exception as e:
            log_to_file("трей: %s" % e)
            self._tray = None

    def show_window(self):
        """Показать окно из трея."""
        w = self._win
        if not w:
            return False
        try:
            w.show()
            w.restore()
            log_to_file("окно восстановлено из трея")
            return True
        except Exception:
            return False

    def toggle_engine(self):
        """Включить/выключить движок (из меню трея)."""
        if self.proc:
            self.stop_engine()
        else:
            self.start_engine()
        if self._tray is not None:
            self._tray.set_active(bool(self.proc))
        return True

    def quit_app(self):
        """Полный выход: остановить движок, убрать иконку, закрыть окно."""
        try:
            if self._tray is not None:
                self._tray.stop()
                self._tray = None
        except Exception:
            pass
        self.stop_engine()
        w = self._win
        if w:
            try:
                w.destroy()
            except Exception:
                pass
        log_to_file("приложение завершено")
        return True

    # ---------------------------------------------------------- сервис
    def ping(self):
        return "ok"


def main():
    silent = "--silent" in sys.argv

    api = Api()
    window = webview.create_window(
        "RAZBLOCK", url=UI, js_api=api,
        width=940, height=740, min_size=(820, 600),
        background_color="#101014",
        frameless=True,          # своя панель заголовка вместо рамки Windows
        easy_drag=True,          # перетаскивание за любую область окна
        resizable=True,          # окно можно растягивать
        hidden=silent,           # --silent: старт без окна, только движок
    )
    api._win = window

    # сертификаты ставятся один раз — при первом запуске
    try:
        _st = razcerts.status(APP_DIR)
        _missing = [c["name"] for c in _st if not c["installed"]]
        if _missing:
            log_to_file("не хватает сертификатов: %s — устанавливаю" % ", ".join(_missing))
            _r = razcerts.ensure(APP_DIR)
            if _r.get("installed"):
                log_to_file("сертификаты установлены: %s" % ", ".join(_r["installed"]))
            if _r.get("failed"):
                log_to_file("сертификаты ОШИБКА: %s" % "; ".join(_r["failed"]))
    except Exception as _e:
        log_to_file("проверка сертификатов: %s" % _e)

    if silent:
        api._ensure_tray()
        log_to_file("запуск в фоне (--silent)")
    webview.start(gui="edgechromium", debug=False)


import sys as _sys
if '--diag' in _sys.argv:
    from app import razdiag
    razdiag.run_diag()
    _sys.exit(0)

if __name__ == "__main__":
    main()
