"""
razenv.py — диагностика окружения.

Проверяет, что мешает обходу работать. Многие программы ставят
свои сетевые фильтры и конфликтуют с WinDivert: трафик
перехватывается дважды, обход ломается, а причина невидна.

Что проверяется:
  1. Base Filtering Engine — служба Windows, без неё WinDivert не работает
  2. Системный прокси — перехватывает трафик до нас
  3. TCP timestamps — нужны для fooling=ts (без них фейки не проходят)
  4. Зависший драйвер WinDivert — остаётся в памяти после падения
  5. Конфликтующие программы: Adguard, Killer, Intel Connectivity,
     Check Point, SmartByte
  6. VPN-службы — меняют маршрут, обход перестаёт работать
  7. Защищённый DNS (DoH) — мешает подмене через hosts

Запуск:
    python razenv.py
"""
import os
import re
import subprocess
import sys


def run(args, timeout=15):
    """Запускает команду, возвращает (код, stdout)."""
    try:
        r = subprocess.run(args, capture_output=True, text=True,
                           encoding="cp866", errors="ignore",
                           creationflags=subprocess.CREATE_NO_WINDOW,
                           timeout=timeout)
        return r.returncode, (r.stdout or "") + (r.stderr or "")
    except subprocess.TimeoutExpired:
        return -1, "таймаут"
    except Exception as e:
        return -1, str(e)


def check_bfe():
    """Base Filtering Engine — обязательна для WinDivert."""
    code, out = run(["sc", "query", "BFE"])
    if "RUNNING" in out.upper():
        return True, "работает", ""
    return False, "НЕ РАБОТАЕТ", "Без этой службы обход невозможен. Включите: services.msc -> Base Filtering Engine"


def check_proxy():
    """Системный прокси ломает обход."""
    code, out = run(["reg", "query",
                     r"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                     "/v", "ProxyEnable"])
    enabled = "0x1" in out
    if not enabled:
        return True, "выключен", ""

    code2, out2 = run(["reg", "query",
                       r"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                       "/v", "ProxyServer"])
    server = ""
    m = re.search(r"ProxyServer\s+REG_SZ\s+(\S+)", out2)
    if m:
        server = m.group(1)
    return False, "ВКЛЮЧЁН: " + (server or "?"), \
        "Прокси перехватывает трафик раньше обхода. Отключите, если не используете."


def check_timestamps():
    """TCP timestamps нужны для fooling=ts."""
    code, out = run(["netsh", "interface", "tcp", "show", "global"])
    if re.search(r"[Tt]imestamps.*enabled", out):
        return True, "включены", ""
    return False, "ВЫКЛЮЧЕНЫ", "Фейки с порчей timestamp не работают. Включить: netsh interface tcp set global timestamps=enabled"


def check_windivert():
    """Зависший драйвер WinDivert после падения программы."""
    code, out = run(["sc", "query", "WinDivert"])
    loaded = "RUNNING" in out.upper() or "STOP_PENDING" in out.upper()

    # работает ли наш движок
    code2, out2 = run(["tasklist", "/FI", "IMAGENAME eq razsplitcore.exe"])
    engine = "razsplitcore" in out2.lower()

    if loaded and not engine:
        return False, "ЗАВИС", "Драйвер загружен, а движок не работает. Останавливаю..."
    if loaded and engine:
        return True, "работает (движок запущен)", ""
    return True, "не загружен", ""


def check_conflicts():
    """Программы, которые конфликтуют с обходом."""
    code, out = run(["sc", "query"])
    services = out.upper()

    code2, procs = run(["tasklist"])
    procs_up = procs.upper()

    found = []

    # Adguard
    if "ADGUARDSVC" in procs_up:
        found.append(("AdGuard", "ломает голос Discord. Закройте AdGuard."))

    # Killer (сетевой ускоритель, ставится с ноутбуками)
    if "KILLER" in services:
        found.append(("Killer", "конфликтует с обходом. Отключите службы Killer."))

    # Intel Connectivity
    if "CONNECTIVITY" in services and "INTEL" in services:
        found.append(("Intel Connectivity", "сетевой фильтр Intel. Отключите: services.msc"))

    # Check Point
    if "TRACSRVWRAPPER" in services or "EPWD" in services:
        found.append(("Check Point", "VPN/фаервол конфликтует. Удалите Check Point."))

    # SmartByte
    if "SMARTBYTE" in services:
        found.append(("SmartByte", "конфликтует. Отключите через services.msc"))

    return len(found) == 0, found


def check_vpn():
    """VPN меняет маршрут — обход перестаёт работать."""
    code, out = run(["sc", "query"])
    vpn = []
    for line in out.splitlines():
        if "VPN" in line.upper() and "SERVICE_NAME" in line.upper():
            name = line.split(":", 1)[1].strip()
            if name:
                vpn.append(name)

    if vpn:
        return False, "найдены: " + ", ".join(vpn[:4]), \
            "VPN меняет маршрут. Если он не нужен — отключите."
    return True, "не найдены", ""


def check_doh():
    """Защищённый DNS мешает подмене через hosts."""
    ps = r"""
$n = 0
try {
  Get-ChildItem -Recurse -Path 'HKLM:\System\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\' -ErrorAction SilentlyContinue |
    ForEach-Object { $p = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue; if ($p.DohFlags -gt 0) { $n++ } }
} catch {}
Write-Output $n
"""
    code, out = run(["powershell", "-NoProfile", "-Command", ps], timeout=20)
    try:
        n = int(out.strip().splitlines()[-1])
    except Exception:
        n = 0
    if n > 0:
        return True, "используется (DoH)", ""
    return True, "не настроен", ""


def fix_windivert():
    """Останавливает зависший драйвер."""
    run(["sc", "stop", "WinDivert"])
    run(["sc", "delete", "WinDivert"])


def fix_timestamps():
    """Включает TCP timestamps."""
    code, out = run(["netsh", "interface", "tcp", "set", "global", "timestamps=enabled"])
    return code == 0


def run_all(fix=True):
    """
    Запускает все проверки.
    Возвращает список: {name, ok, status, advice, fixed}
    """
    results = []

    # 1. Base Filtering Engine
    ok, status, advice = check_bfe()
    results.append({"name": "Base Filtering Engine", "ok": ok,
                    "status": status, "advice": advice, "fixed": ""})

    # 2. Прокси
    ok, status, advice = check_proxy()
    results.append({"name": "Системный прокси", "ok": ok,
                    "status": status, "advice": advice, "fixed": ""})

    # 3. TCP timestamps
    ok, status, advice = check_timestamps()
    fixed = ""
    if not ok and fix:
        if fix_timestamps():
            ok, status, fixed = True, "включены (исправлено)", "включил автоматически"
        else:
            fixed = "не удалось включить"
    results.append({"name": "TCP timestamps", "ok": ok,
                    "status": status, "advice": advice, "fixed": fixed})

    # 4. WinDivert
    ok, status, advice = check_windivert()
    fixed = ""
    if not ok and fix and "завис" in status.lower():
        fix_windivert()
        ok, status, fixed = True, "очищен", "остановил зависший драйвер"
    results.append({"name": "Драйвер WinDivert", "ok": ok,
                    "status": status, "advice": advice, "fixed": fixed})

    # 5. Конфликты
    ok, found = check_conflicts()
    status = "не найдены" if ok else "; ".join(n for n, _ in found)
    advice = "" if ok else " | ".join(a for _, a in found)
    results.append({"name": "Конфликтующие программы", "ok": ok,
                    "status": status, "advice": advice, "fixed": ""})

    # 6. VPN
    ok, status, advice = check_vpn()
    results.append({"name": "VPN-службы", "ok": ok,
                    "status": status, "advice": advice, "fixed": ""})

    # 7. DoH
    ok, status, advice = check_doh()
    results.append({"name": "Защищённый DNS", "ok": ok,
                    "status": status, "advice": advice, "fixed": ""})

    return results


def main():
    print("=" * 70)
    print("  ДИАГНОСТИКА ОКРУЖЕНИЯ")
    print("=" * 70)
    print()

    results = run_all(fix=True)

    problems = 0
    for r in results:
        mark = "OK " if r["ok"] else "!! "
        print("  %s %-28s %s" % (mark, r["name"], r["status"]))
        if r["advice"] and not r["ok"]:
            print("      -> " + r["advice"])
        if r["fixed"]:
            print("      исправлено: " + r["fixed"])
        if not r["ok"]:
            problems += 1

    print()
    print("=" * 70)
    if problems:
        print("  ТРЕБУЕТ ВНИМАНИЯ: %d" % problems)
    else:
        print("  Всё в порядке — ничего не мешает обходу")
    print("=" * 70)
    return 0


if __name__ == "__main__":
    sys.exit(main())
