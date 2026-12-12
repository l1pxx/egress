"""
razautostart.py — автозапуск RAZBLOCK при входе в систему.

Что делает:
  register()   — создаёт задачу в Планировщике Windows с правами администратора
                 (без UAC-запроса при каждом входе) и запускает программу
                 в свёрнутом виде.
  unregister() — удаляет задачу.
  is_registered() — проверяет, включён ли автозапуск.

Почему Планировщик, а не папка «Автозагрузка»:
  движку нужны права администратора, а ярлык в автозагрузке их не даёт
  без запроса UAC. Задача с «наивысшими правами» запускает тихо.

Запуск из консоли:
    python razautostart.py on
    python razautostart.py off
    python razautostart.py status
"""
import os
import subprocess
import sys

TASK_NAME = "RAZBLOCK"
APP_NAME = "RAZBLOCK.exe"


def app_path():
    """Полный путь к RAZBLOCK.exe (или к razapp.py при запуске из исходников)."""
    if getattr(sys, "frozen", False):
        return os.path.abspath(sys.executable)
    base = os.path.dirname(os.path.abspath(__file__))
    exe = os.path.join(base, "dist", APP_NAME)
    if os.path.exists(exe):
        return exe
    return os.path.join(base, APP_NAME)   # запасной путь, задаётся при регистрации


def is_registered():
    r = subprocess.run(["schtasks", "/Query", "/TN", TASK_NAME],
                       capture_output=True, text=True,
                       encoding="cp866", errors="ignore")
    return r.returncode == 0


def register(exe_path=None, silent=True):
    """
    Создаёт задачу автозапуска.
    silent=True — программа стартует свёрнутой (только работа движка).
    """
    exe = exe_path or app_path()
    if not os.path.exists(exe):
        return False, "не найден %s" % exe

    args = '"%s"' % exe
    if silent:
        args += " --silent"

    # /RL HIGHEST — наивысшие права (без UAC), /SC ONLOGON — при входе
    cmd = [
        "schtasks", "/Create",
        "/TN", TASK_NAME,
        "/TR", args,
        "/SC", "ONLOGON",
        "/RL", "HIGHEST",
        "/F",
    ]
    r = subprocess.run(cmd, capture_output=True, text=True,
                       encoding="cp866", errors="ignore")
    if r.returncode != 0:
        msg = (r.stdout or "") + (r.stderr or "")
        if "отказано" in msg.lower() or "access is denied" in msg.lower():
            return False, ("нужны права администратора: "
                           "запустите приложение или этот скрипт от имени администратора")
        return False, msg.strip()[:300]
    return True, "автозапуск включён"


def unregister():
    r = subprocess.run(["schtasks", "/Delete", "/TN", TASK_NAME, "/F"],
                       capture_output=True, text=True,
                       encoding="cp866", errors="ignore")
    if r.returncode != 0 and is_registered():
        return False, (r.stdout or r.stderr or "").strip()[:300]
    return True, "автозапуск выключен"


def status():
    if is_registered():
        r = subprocess.run(["schtasks", "/Query", "/TN", TASK_NAME, "/FO", "LIST"],
                           capture_output=True, text=True,
                           encoding="cp866", errors="ignore")
        return True, r.stdout.strip()
    return False, "задача не создана"


def main():
    what = sys.argv[1] if len(sys.argv) > 1 else "status"
    if what == "on":
        ok, msg = register()
    elif what == "off":
        ok, msg = unregister()
    else:
        ok, msg = status()
    print(("OK: " if ok else "ОШИБКА: ") + msg)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
