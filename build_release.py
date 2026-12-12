"""
Сборка RAZBLOCK в чистую папку — режим onedir.

Что делает:
  1. Собирает приложение в папку RAZBLOCK_release\\ (не один exe,
     а папка: exe + библиотеки + _internal).
  2. Кладёт рядом файлы движка, списки, профили, интерфейс, сертификаты.
  3. Убирает мусор (кэш PyInstaller, старые сборки).

Почему onedir, а не onefile:
  onefile при КАЖДОМ запуске распаковывается в %TEMP%\\_MEIxxxxx.
  Если приложение падает или его снимают через диспетчер — папка
  остаётся. Накопилось 35 папок на 1 ГБ, Temp переполнился и
  программа перестала запускаться («Could not create temporary
  directory»). onedir ничего не распаковывает.

Запуск:
    python build_release.py
"""
import os
import shutil
import subprocess
import sys

BASE = os.path.dirname(os.path.abspath(__file__))
RELEASE = os.path.join("C:" + os.sep, "Program Files", "RAZBLOCK")  # .NET не грузится с OneDrive
BUILD = os.path.join(BASE, "build_release")
DIST = os.path.join(BASE, "dist_release")
APP_NAME = "RAZBLOCK"

# файлы движка и драйвера — лежат рядом с exe
RUNTIME_FILES = [
    ("razsplitcore.exe", "razsplitcore.exe"),
    ("WinDivert.dll", "WinDivert.dll"),
    ("WinDivert64.sys", "WinDivert64.sys"),
]

# папки с данными
RUNTIME_DIRS = ["lists", "config", "patterns", "ui", "certs"]


def check():
    """Проверяет, что всё на месте."""
    missing = []
    for src, _ in RUNTIME_FILES:
        if not os.path.exists(os.path.join(BASE, src)):
            missing.append(src)
    for d in RUNTIME_DIRS:
        if not os.path.isdir(os.path.join(BASE, d)):
            missing.append(d + "/")
    if not os.path.exists(os.path.join(BASE, "app", "razapp.py")):
        missing.append("app/razapp.py")
    return missing


def build():
    """Собирает приложение через PyInstaller (onedir)."""
    cmd = [
        sys.executable, "-m", "PyInstaller",
        "--noconfirm", "--clean",
        "--onedir",                       # ← папка, не архив
        "--windowed",                     # без консольного окна
        "--name", APP_NAME,
        "--distpath", DIST,
        "--workpath", BUILD,
        # скрытые импорты для WebView2
        "--paths", BASE,                 # корень проекта для пакетов
        "--hidden-import", "webview.platforms.edgechromium",
        "--hidden-import", "clr_loader",
        "--hidden-import", "pythonnet",
        # пакеты приложения
        "--hidden-import", "app",
        "--hidden-import", "net",
        "--hidden-import", "system",
        # модули (PyInstaller не видит динамический импорт)
        "--hidden-import", "app.raztray",
        "--hidden-import", "app.razdiag",
        "--hidden-import", "net.razpick",
        "--hidden-import", "net.razcheck",
        "--hidden-import", "net.razmedia",
        "--hidden-import", "system.razenv",
        "--hidden-import", "system.razautostart",
        "--hidden-import", "system.razsettings",
        "--hidden-import", "system.razhosts",
        "--hidden-import", "system.razcerts",
        # .NET-зависимости pythonnet: без них onedir не находит
        # Python.Runtime.dll и падает на старте
        "--collect-all", "pythonnet",
        "--collect-all", "clr_loader",
        "--collect-all", "webview",
        "app/razapp.py",
    ]
    print("  сборка...")
    r = subprocess.run(cmd, cwd=BASE, capture_output=True, text=True,
                       encoding="utf-8", errors="ignore")
    if r.returncode != 0:
        print("  ОШИБКА:")
        tail = (r.stderr or r.stdout or "")[-1500:]
        for line in tail.splitlines():
            print("    " + line)
        return False
    return True


def pack():
    """Кладёт в собранную папку файлы движка и данные."""
    src_dir = os.path.join(DIST, APP_NAME)
    exe = os.path.join(src_dir, APP_NAME + ".exe")
    if not os.path.exists(exe):
        print("  exe не найден: " + exe)
        return False

    for name, dst in RUNTIME_FILES:
        s = os.path.join(BASE, name)
        d = os.path.join(src_dir, dst)
        if not os.path.exists(s):
            continue
        try:
            shutil.copy2(s, d)
        except PermissionError:
            print("  %s занят — скопируйте вручную" % dst)

    for name in RUNTIME_DIRS:
        s = os.path.join(BASE, name)
        t = os.path.join(src_dir, name)
        if not os.path.isdir(s):
            continue
        if os.path.isdir(t):
            shutil.rmtree(t, ignore_errors=True)
        shutil.copytree(s, t)

    # если пользователь запускал сборку раньше — не затираем логи
    logs = os.path.join(src_dir, "logs")
    os.makedirs(logs, exist_ok=True)
    return True


def clean_release():
    """Убирает старую папку с готовой сборкой."""
    if os.path.isdir(RELEASE):
        try:
            shutil.rmtree(RELEASE)
            print("  старая папка удалена")
        except PermissionError:
            print("  НЕ УДАЛОСЬ: закройте RAZBLOCK.exe и повторите")
            return False
    return True


def move_to_release():
    """Переносит собранное в чистую папку."""
    src_dir = os.path.join(DIST, APP_NAME)
    os.makedirs(RELEASE, exist_ok=True)
    for item in os.listdir(src_dir):
        s = os.path.join(src_dir, item)
        d = os.path.join(RELEASE, item)
        if os.path.isdir(s):
            if os.path.isdir(d):
                shutil.rmtree(d, ignore_errors=True)
            shutil.copytree(s, d)
        else:
            shutil.copy2(s, d)
    return True


def main():
    print("=" * 60)
    print("  СБОРКА RAZBLOCK (папка, не архив)")
    print("=" * 60)

    missing = check()
    if missing:
        print("  НЕ ХВАТАЕТ:")
        for m in missing:
            print("    - " + m)
        return 1
    print("  всё на месте")

    if os.path.exists(os.path.join(BASE, "dist")):
        pass

    if not build():
        return 1
    print("  собрано")

    if not pack():
        return 1
    print("  данные добавлены")

    if not clean_release():
        return 1

    if not move_to_release():
        return 1
    print("  папка готова")

    # убираем промежуточные папки
    shutil.rmtree(BUILD, ignore_errors=True)
    shutil.rmtree(DIST, ignore_errors=True)
    print("  мусор убран")

    # считаем размер
    total = 0
    for root, _, files in os.walk(RELEASE):
        for f in files:
            try:
                total += os.path.getsize(os.path.join(root, f))
            except OSError:
                pass

    print()
    print("=" * 60)
    print("  ГОТОВО: %s" % RELEASE)
    print("  размер: %.1f МБ" % (total / (1024 * 1024)))
    print("=" * 60)
    print()
    print("  Запуск: RAZBLOCK.exe от имени администратора.")
    print("  Весь интерфейс и настройки пишутся в config/ и logs/.")
    return 0


if __name__ == "__main__":
    sys.exit(main())




