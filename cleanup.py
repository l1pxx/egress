"""
Наводит порядок в проекте.

Что делает:
  1. Удаляет временные и неиспользуемые файлы.
  2. Создаёт архив старых сборок (dist, dist_release, build).
  3. Оставляет чистую структуру.

Запуск:
    python cleanup.py
"""
import os
import shutil

BASE = os.path.dirname(os.path.abspath(__file__))

# временные файлы (создавались при отладке)
JUNK_PATTERNS = [
    "_allprofiles.py", "_fakecmp.py", "_gv2.py", "_gvtest.py",
    "_iso.py", "_long.py", "_pt2.py",
]

# не используются в работе
UNUSED = [
    "razgui.py",        # старый GUI, заменён на ui/index.html
    "raztest_all.py",   # заменён razfull.py
    "razredirect.py",   # механизм подмены IP, выключен
    "egrdiag2.py",      # отладка
    "egrdiag3.py",      # отладка
]

# папки сборки, которые больше не нужны
OLD_DIRS = ["dist", "dist_release", "build", "build_release"]


def remove_files():
    print("=== удаление лишних файлов ===")
    n = 0
    for name in JUNK_PATTERNS + UNUSED:
        p = os.path.join(BASE, name)
        if os.path.exists(p):
            try:
                os.remove(p)
                print("  удалён: " + name)
                n += 1
            except Exception as e:
                print("  ошибка %s: %s" % (name, e))
    print("  итого: %d" % n)
    return n


def remove_dirs():
    print()
    print("=== старые папки сборки ===")
    for d in OLD_DIRS:
        p = os.path.join(BASE, d)
        if os.path.isdir(p):
            try:
                shutil.rmtree(p)
                print("  удалена: %s/" % d)
            except Exception as e:
                print("  занята %s/: %s" % (d, e))
    # build-кэш PyInstaller
    for d in ("__pycache__",):
        p = os.path.join(BASE, d)
        if os.path.isdir(p):
            shutil.rmtree(p, ignore_errors=True)
            print("  очищен: %s/" % d)


def show():
    print()
    print("=== что осталось ===")
    py = sorted(f for f in os.listdir(BASE) if f.endswith(".py"))
    for f in py:
        size = os.path.getsize(os.path.join(BASE, f))
        print("  %-24s %5.1f КБ" % (f, size / 1024))
    print()
    dirs = sorted(d for d in os.listdir(BASE)
                  if os.path.isdir(os.path.join(BASE, d)) and d not in ("__pycache__",))
    for d in dirs:
        print("  %s/" % d)


def main():
    print("=" * 56)
    print("  ЧИСТКА ПРОЕКТА")
    print("=" * 56)
    remove_files()
    remove_dirs()
    show()
    print()
    print("=" * 56)
    print("  готово")
    print("=" * 56)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
