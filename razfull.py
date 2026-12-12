"""
Полная проверка заблокированных в РФ сервисов.

Список составлен по открытым источникам:
  - RU Blocked (RKN): YouTube, Discord, Facebook, Instagram, X, Telegram,
    WhatsApp, Roblox
  - RU Blocked (Geo): ChatGPT, Claude, Gemini, Spotify, Supercell, TikTok
  - плюс LinkedIn, Signal, Viber, SoundCloud и другие

Запуск:
    python razfull.py            — с движком
    python razfull.py without    — без движка
"""
import os
import socket
import ssl
import subprocess
import sys
import threading
import time

BASE = os.path.dirname(os.path.abspath(__file__))
EXE = os.path.join(BASE, "razsplitcore.exe")

GROUPS = [
    ("YouTube", [
        ("www.youtube.com", "сайт"),
        ("youtubei.googleapis.com", "API"),
        ("redirector.googlevideo.com", "видео"),
        ("i.ytimg.com", "превью"),
        ("yt3.ggpht.com", "картинки"),
    ]),
    ("Discord", [
        ("discord.com", "сайт"),
        ("gateway.discord.gg", "шлюз"),
        ("cdn.discordapp.com", "файлы"),
    ]),
    ("Instagram / Facebook", [
        ("www.instagram.com", "Instagram"),
        ("i.instagram.com", "  API"),
        ("www.facebook.com", "Facebook"),
        ("graph.facebook.com", "  API"),
    ]),
    ("X (Twitter)", [
        ("x.com", "X"),
        ("twitter.com", "twitter.com"),
        ("api.twitter.com", "API"),
    ]),
    ("Telegram", [
        ("telegram.org", "сайт"),
        ("web.telegram.org", "веб"),
        ("api.telegram.org", "API"),
        ("t.me", "ссылки"),
    ]),
    ("WhatsApp", [
        ("www.whatsapp.com", "сайт"),
        ("web.whatsapp.com", "веб"),
        ("graph.whatsapp.com", "API"),
    ]),
    ("ИИ-сервисы (гео)", [
        ("chatgpt.com", "ChatGPT"),
        ("api.openai.com", "  API"),
        ("claude.ai", "Claude"),
        ("gemini.google.com", "Gemini"),
        ("grok.com", "Grok"),
        ("www.perplexity.ai", "Perplexity"),
    ]),
    ("Прочее (гео/RKN)", [
        ("open.spotify.com", "Spotify"),
        ("www.tiktok.com", "TikTok"),
        ("www.roblox.com", "Roblox"),
        ("www.linkedin.com", "LinkedIn"),
        ("soundcloud.com", "SoundCloud"),
        ("signal.org", "Signal"),
        ("www.viber.com", "Viber"),
        ("rutracker.org", "RuTracker"),
    ]),
    ("Контроль (не блокируются)", [
        ("www.google.com", "Google"),
        ("github.com", "GitHub"),
        ("www.twitch.tv", "Twitch"),
        ("www.reddit.com", "Reddit"),
        ("ya.ru", "Яндекс"),
    ]),
]


def probe(host, timeout=6.0):
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
    except socket.gaierror:
        return None, "DNS нет", "-"
    try:
        t0 = time.time()
        s = socket.create_connection((ip, 443), timeout=timeout)
        ctx = ssl.create_default_context()
        ctx.wrap_socket(s, server_hostname=host).close()
        return True, "OK", "%s %.0fмс" % (ip, (time.time() - t0) * 1000)
    except ssl.SSLCertVerificationError:
        return False, "сертификат", ip
    except socket.timeout:
        return False, "таймаут", ip
    except ConnectionResetError:
        return False, "сброс", ip
    except Exception as e:
        return False, type(e).__name__[:16], ip


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "with"
    proc = None

    if mode == "with":
        proc = subprocess.Popen([EXE], cwd=BASE,
                                stdout=subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        time.sleep(3)

    all_hosts = [h for _, hs in GROUPS for h, _ in hs]
    res = {}

    def w(h):
        res[h] = probe(h)

    ths = [threading.Thread(target=w, args=(h,)) for h in all_hosts]
    for t in ths:
        t.start()
    for t in ths:
        t.join(timeout=25)

    total_ok = 0
    total = 0
    print()
    print("=" * 68)
    for gname, hosts in GROUPS:
        print()
        print("  " + gname)
        print("  " + "-" * 64)
        for h, label in hosts:
            ok, st, extra = res.get(h, (False, "?", "-"))
            mark = " OK " if ok else " -- "
            print("  %s %-30s %-12s %s" % (mark, h, st, extra))
            total += 1
            if ok:
                total_ok += 1

    print()
    print("=" * 68)
    print("  ИТОГО: %d из %d работает" % (total_ok, total))
    print("=" * 68)

    if proc:
        proc.terminate()


if __name__ == "__main__":
    main()
