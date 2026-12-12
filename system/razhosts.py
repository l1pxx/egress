"""
razhosts.py — управление записями в системном файле hosts.

Зачем: некоторые заблокированные серверы обходятся не на уровне
пакетов, а подменой адреса через hosts. Например превью YouTube
(i.ytimg.com) недоступны по своему пулу адресов, но тот же контент
отдаёт сервер из рабочей сети.

Как работает:
    apply(app_dir)   — добавить записи из config/hosts-fix.txt
    remove(app_dir)  — убрать все записи RAZBLOCK
    status(app_dir)  — есть ли записи сейчас

Записи помечаются маркером, чтобы их легко было найти и убрать.
Файл hosts требует прав администратора.
"""
import os
import subprocess
import time

MARK_BEGIN = "# >>> RAZBLOCK >>>"
MARK_END = "# <<< RAZBLOCK <<<"


def hosts_path():
    root = os.environ.get("SystemRoot", r"C:\Windows")
    return os.path.join(root, "System32", "drivers", "etc", "hosts")


def rules_file(app_dir):
    return os.path.join(app_dir, "config", "hosts-fix.txt")


def read_rules(app_dir):
    """
    Читает config/hosts-fix.txt.
    Формат строки:  <ip> <домен> [комментарий]
    Пустые строки и строки с # пропускаются.
    """
    out = []
    p = rules_file(app_dir)
    try:
        with open(p, "r", encoding="utf-8") as f:
            for line in f:
                line = line.split("#")[0].strip()
                if not line:
                    continue
                parts = line.split()
                if len(parts) >= 2:
                    out.append((parts[0], parts[1]))
    except OSError:
        pass
    return out


def _read_hosts():
    try:
        with open(hosts_path(), "r", encoding="utf-8", errors="ignore") as f:
            return f.read()
    except OSError:
        return ""


def _write_hosts(text):
    """Пишет файл. Возвращает (ok, error)."""
    p = hosts_path()
    try:
        with open(p, "w", encoding="utf-8", newline="\r\n") as f:
            f.write(text)
        return True, ""
    except PermissionError:
        return False, "нужны права администратора"
    except Exception as e:
        return False, str(e)[:160]


def _strip_block(text):
    """Убирает блок RAZBLOCK из текста hosts."""
    lines = text.splitlines()
    out = []
    inside = False
    for line in lines:
        s = line.strip()
        if s == MARK_BEGIN:
            inside = True
            continue
        if s == MARK_END:
            inside = False
            continue
        if inside:
            continue
        out.append(line)
    # убираем лишние пустые строки в конце
    while out and not out[-1].strip():
        out.pop()
    return "\n".join(out) + "\n"


def apply(app_dir):
    """
    Добавляет записи из hosts-fix.txt в системный hosts.
    Возвращает {"ok": bool, "added": N, "error": str}.
    """
    rules = read_rules(app_dir)
    if not rules:
        return {"ok": False, "added": 0, "error": "нет правил в config/hosts-fix.txt"}

    text = _read_hosts()
    text = _strip_block(text)

    block = [MARK_BEGIN, "# Записи добавлены RAZBLOCK. Удаляются кнопкой в приложении."]
    for ip, host in rules:
        block.append("%s %s" % (ip, host))
    block.append(MARK_END)

    new_text = text.rstrip() + "\n\n" + "\n".join(block) + "\n"
    ok, err = _write_hosts(new_text)
    if not ok:
        return {"ok": False, "added": 0, "error": err}

    flush_dns()
    return {"ok": True, "added": len(rules), "error": ""}


def remove(app_dir):
    """Убирает все записи RAZBLOCK из hosts."""
    text = _read_hosts()
    if MARK_BEGIN not in text:
        return {"ok": True, "removed": 0, "error": ""}
    new_text = _strip_block(text)
    ok, err = _write_hosts(new_text)
    if not ok:
        return {"ok": False, "removed": 0, "error": err}
    flush_dns()
    return {"ok": True, "removed": 1, "error": ""}


def status(app_dir):
    """Проверяет, есть ли записи RAZBLOCK в hosts."""
    text = _read_hosts()
    present = MARK_BEGIN in text
    count = 0
    if present:
        inside = False
        for line in text.splitlines():
            s = line.strip()
            if s == MARK_BEGIN:
                inside = True
                continue
            if s == MARK_END:
                inside = False
                continue
            if inside and s and not s.startswith("#"):
                count += 1
    return {"present": present, "count": count,
            "rules": read_rules(app_dir)}


def flush_dns():
    """Сбрасывает DNS-кэш, чтобы изменения применились сразу."""
    try:
        subprocess.run(["ipconfig", "/flushdns"], capture_output=True,
                       creationflags=subprocess.CREATE_NO_WINDOW, timeout=10)
        return True
    except Exception:
        return False
