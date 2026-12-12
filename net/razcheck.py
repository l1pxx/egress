"""
razcheck.py — проверка доступности сервисов: что блокируется, а что нет.

Запускается из GUI на вкладке «Проверка» и из консоли.
Проверяет TCP + TLS к набору хостов и показывает, где нужен обход.

Причина блокировки определяется по типу ошибки:
  SNI      — TCP проходит, рвётся рукопожатие (обходится движком)
  IP       — TCP не устанавливается вообще (нужен прокси)
  DNS      — имя не резолвится
  OK       — доступно без обхода

Запуск:
    python razcheck.py                 все сервисы
    python razcheck.py youtube         только одна группа
"""
import socket
import ssl
import sys
import threading
import time

# группа -> список хостов
SERVICES = {
    "youtube": [
        "www.youtube.com", "youtubei.googleapis.com",
        "redirector.googlevideo.com", "i.ytimg.com", "yt3.ggpht.com",
    ],
    "google": [
        "www.google.com", "www.gstatic.com", "fonts.googleapis.com",
    ],
    "discord": [
        "discord.com", "gateway.discord.gg", "cdn.discordapp.com",
    ],
    "telegram": [
        "telegram.org", "web.telegram.org", "api.telegram.org", "t.me",
    ],
    "twitter": [
        "x.com", "twitter.com", "api.twitter.com",
    ],
    "instagram": [
        "www.instagram.com", "i.instagram.com",
    ],
    "facebook": [
        "www.facebook.com", "graph.facebook.com",
    ],
    "whatsapp": [
        "www.whatsapp.com", "web.whatsapp.com",
    ],
    "ai": [
        "chatgpt.com", "api.openai.com", "claude.ai",
        "gemini.google.com", "grok.com", "www.perplexity.ai",
    ],
    "games": [
        "services.api.unity.com", "ns.photonengine.io",
        "api.kineticgames.com", "www.roblox.com",
    ],
    "media": [
        "open.spotify.com", "www.tiktok.com", "soundcloud.com",
        "www.twitch.tv", "www.reddit.com",
    ],
    "other": [
        "www.linkedin.com", "signal.org", "www.viber.com", "rutracker.org",
    ],
    "control": [
        "github.com", "ya.ru",
    ],
}


def check_host(host, timeout=6.0):
    """
    Проверяет хост. Возвращает (статус, детали).
    статус: OK | SNI | IP | DNS | ERR
    """
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
    except socket.gaierror:
        return "DNS", ""

    ctx = ssl.create_default_context()

    # 1. TCP
    try:
        t0 = time.time()
        s = socket.create_connection((ip, 443), timeout=timeout)
        ms = (time.time() - t0) * 1000
    except (socket.timeout, TimeoutError):
        # соединение не устанавливается — блок по адресу
        return "IP", ip
    except ConnectionResetError:
        return "IP", ip + " сброс"
    except OSError as e:
        return "ERR", "%s %s" % (ip, type(e).__name__)

    # 2. TLS
    try:
        ss = ctx.wrap_socket(s, server_hostname=host)
        ss.close()
        return "OK", "%s %.0fмс" % (ip, ms)
    except (socket.timeout, TimeoutError):
        return "SNI", ip
    except ssl.SSLCertVerificationError:
        return "SNI", ip + " сертификат"
    except ssl.SSLError:
        return "SNI", ip
    except OSError:
        return "SNI", ip
    finally:
        try:
            s.close()
        except Exception:
            pass


# что нужно для каждого статуса
ADVICE = {
    "OK": "",
    "SNI": "обход",       # движок справится
    "IP": "прокси",       # нужен другой маршрут
    "DNS": "DNS",
    "ERR": "",
}


def check_group(name, callback=None):
    hosts = SERVICES.get(name, [])
    results = []
    for h in hosts:
        st, det = check_host(h)
        results.append((h, st, det))
        if callback:
            callback(h, st, det)
    return results


def check_all(callback=None):
    """Проверяет все группы — хосты внутри группы параллельно."""
    out = {}

    for name, hosts in SERVICES.items():
        res = []
        lock = threading.Lock()

        def work(h):
            st, det = check_host(h)
            with lock:
                res.append((h, st, det))
            if callback:
                callback(h, st, det)

        ths = [threading.Thread(target=work, args=(h,)) for h in hosts]
        for t in ths:
            t.start()
        for t in ths:
            t.join(timeout=20)
        out[name] = res

    return out


def main():
    only = sys.argv[1] if len(sys.argv) > 1 else None
    groups = [only] if only else list(SERVICES.keys())

    print("%-12s %-30s %-7s %-10s %s"
          % ("группа", "хост", "статус", "нужно", "адрес"))
    print("-" * 78)

    counts = {"OK": 0, "SNI": 0, "IP": 0, "DNS": 0, "ERR": 0}
    for g in groups:
        for host, st, det in check_group(g):
            counts[st] = counts.get(st, 0) + 1
            print("%-12s %-30s %-7s %-10s %s"
                  % (g, host, st, ADVICE.get(st, ""), det))

    print("-" * 78)
    print("доступно: %d   по имени: %d   по адресу: %d   DNS: %d   ошибок: %d"
          % (counts["OK"], counts["SNI"], counts["IP"],
             counts["DNS"], counts["ERR"]))


if __name__ == "__main__":
    main()
