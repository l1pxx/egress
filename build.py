"""
Сборка RAZBLOCK.exe одной командой.

Что делает:
  1. Проверяет наличие исходников, движка и зависимостей.
  2. Запускает PyInstaller в режиме «один файл, без консоли».
  3. Кладёт рядом с готовым exe файлы, которые должны лежать на диске:
     движок, WinDivert, списки, профили, интерфейс.

Запуск:
    python build.py
"""
import os
import shutil
import subprocess
import sys

BASE = os.path.dirname(os.path.abspath(__file__))
DIST = os.path.join(BASE, "dist")
APP_NAME = "RAZBLOCK"

# файлы, которые exe ищет рядом с собой во время работы
RUNTIME_FILES = [
    ("razsplitcore.exe", "razsplitcore.exe"),
    ("WinDivert.dll", "WinDivert.dll"),
    ("WinDivert64.sys", "WinDivert64.sys"),
]
RUNTIME_DIRS = ["lists", "config", "patterns", "ui", "certs"]


def check():
    missing = []
    for src, _ in RUNTIME_FILES:
        if not os.path.exists(os.path.join(BASE, src)):
            missing.append(src)
    for d in RUNTIME_DIRS:
        if not os.path.isdir(os.path.join(BASE, d)):
            missing.append(d + "/")
    if not os.path.exists(os.path.join(BASE, "razapp.py")):
        missing.append("razapp.py")
    return missing


def build():
    cmd = [
        sys.executable, "-m", "PyInstaller",
        "--noconfirm", "--clean",
        "--onefile",
        "--windowed",
        "--name", APP_NAME,
        "--add-data", "ui;ui",
        # скрытые импорты для WebView2
        "--hidden-import", "webview.platforms.edgechromium",
        "--hidden-import", "clr_loader",
        "--hidden-import", "pythonnet",
        # модули самого приложения — PyInstaller их не видит при динамическом импорте
        "--hidden-import", "razpick",
        "--hidden-import", "razcheck",
        "--hidden-import", "razautostart",
        "--hidden-import", "razsettings",
        "--hidden-import", "raztray",
        "--hidden-import", "razhosts",
        "--hidden-import", "razcerts",
        "razapp.py",
    ]
    print(" ".join(cmd))
    r = subprocess.run(cmd, cwd=BASE)
    return r.returncode == 0


def pack():
    """Копирует рядом с exe всё, что нужно движку."""
    exe = os.path.join(DIST, APP_NAME + ".exe")
    if not os.path.exists(exe):
        return False
    for src, dst in RUNTIME_FILES:
        s = os.path.join(BASE, src)
        d = os.path.join(DIST, dst)
        if not os.path.exists(s):
            continue
        # драйвер WinDivert может быть занят запущенной службой —
        # если файл уже на месте и совпадает по размеру, пропускаем
        if os.path.exists(d) and os.path.getsize(d) == os.path.getsize(s):
            try:
                shutil.copy2(s, d)
            except PermissionError:
                print("  %s занят (уже на месте) — пропускаю" % dst)
            continue
        try:
            shutil.copy2(s, d)
        except PermissionError:
            print("  %s занят, скопируйте вручную после остановки службы" % dst)
    for d in RUNTIME_DIRS:
        s = os.path.join(BASE, d)
        t = os.path.join(DIST, d)
        if os.path.isdir(s):
            if os.path.isdir(t):
                shutil.rmtree(t)
            shutil.copytree(s, t)
    return True


def main():
    print("=" * 60)
    print("Сборка %s.exe" % APP_NAME)
    print("=" * 60)
    miss = check()
    if miss:
        print("НЕ ХВАТАЕТ:")
        for m in miss:
            print("  " + m)
        return 1

    print("Исходники на месте.")

    # интерфейс должен лежать внутри exe через --add-data,
    # но пути в razapp.py относительные — это работает при onefile
    if not build():
        print("Сборка не удалась")
        return 1
    if not pack():
        print("exe не найден после сборки")
        return 1

    exe = os.path.join(DIST, APP_NAME + ".exe")
    size = os.path.getsize(exe) / (1024 * 1024)
    print()
    print("=" * 60)
    print("ГОТОВО: %s (%.1f МБ)" % (exe, size))
    print("Рядом лежат: razsplitcore.exe, WinDivert.dll, lists, config, patterns, ui")
    print("Запускать RAZBLOCK.exe от имени администратора.")
    print("=" * 60)
    return 0


if __name__ == "__main__":
    sys.exit(main())




