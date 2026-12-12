"""
razcerts.py — проверка и установка сертификатов.

Зачем: некоторые серверы отдают неполную цепочку сертификатов
(например api.kineticgames.com). Windows не может её проверить и
отказывает в соединении. Скачанные заранее промежуточные
сертификаты решают проблему.

Файлы лежат в папке certs/. При первом запуске приложение проверяет,
установлены ли они, и если нет — ставит автоматически.
"""
import os
import subprocess

CERT_DIR_NAME = "certs"

# обязательные сертификаты (имя файла -> отображаемое имя)
REQUIRED = [
    ("YE2.cer", "YE2"),
    ("Root YE.cer", "Root YE"),
    ("ISRG Root X2.cer", "ISRG Root X2"),
]


def cert_dir(app_dir):
    return os.path.join(app_dir, CERT_DIR_NAME)


def installed(name):
    """Проверяет, установлен ли сертификат в хранилище CA машины."""
    ps = (
        "$c = Get-ChildItem Cert:\\LocalMachine\\CA -ErrorAction SilentlyContinue | "
        "Where-Object { $_.Subject -match '%s' }; "
        "if ($c) { 'YES' } else { 'NO' }" % name.replace("'", "''")
    )
    try:
        r = subprocess.run(
            ["powershell", "-NoProfile", "-Command", ps],
            capture_output=True, text=True, encoding="utf-8", errors="ignore",
            creationflags=subprocess.CREATE_NO_WINDOW, timeout=25)
        return "YES" in (r.stdout or "")
    except Exception:
        return False


def install_one(app_dir, filename):
    """Ставит один сертификат из папки certs в хранилище CA."""
    path = os.path.join(cert_dir(app_dir), filename)
    if not os.path.exists(path):
        return False, "нет файла " + filename
    ps = (
        "$c = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2('%s'); "
        "$s = New-Object System.Security.Cryptography.X509Certificates.X509Store('CA','LocalMachine'); "
        "$s.Open('ReadWrite'); "
        "if (-not ($s.Certificates | Where-Object { $_.Thumbprint -eq $c.Thumbprint })) { $s.Add($c) }; "
        "$s.Close()"
        % path.replace("'", "''")
    )
    try:
        r = subprocess.run(
            ["powershell", "-NoProfile", "-Command", ps],
            capture_output=True, text=True, encoding="utf-8", errors="ignore",
            creationflags=subprocess.CREATE_NO_WINDOW, timeout=40)
        if r.returncode != 0:
            msg = (r.stderr or r.stdout or "").strip()
            return False, msg[:160] or "ошибка установки"
        return True, ""
    except subprocess.TimeoutExpired:
        return False, "таймаут"
    except Exception as e:
        return False, str(e)[:160]


def status(app_dir):
    """
    Проверяет все обязательные сертификаты.
    Возвращает список {name, file, installed, has_file}.
    """
    out = []
    for filename, name in REQUIRED:
        path = os.path.join(cert_dir(app_dir), filename)
        out.append({
            "file": filename,
            "name": name,
            "has_file": os.path.exists(path),
            "installed": installed(name) if os.path.exists(path) else False,
        })
    return out


def ensure(app_dir):
    """
    Ставит недостающие сертификаты.
    Возвращает {"ok", "installed": [...], "failed": [...], "already": int}.
    """
    res = {"ok": True, "installed": [], "failed": [], "already": 0}
    for filename, name in REQUIRED:
        path = os.path.join(cert_dir(app_dir), filename)
        if not os.path.exists(path):
            continue
        if installed(name):
            res["already"] += 1
            continue
        ok, err = install_one(app_dir, filename)
        if ok:
            res["installed"].append(name)
        else:
            res["failed"].append("%s: %s" % (name, err))
            res["ok"] = False
    return res
