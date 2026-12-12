"""Проверяет отобранные полезные домены."""
import os
import socket
import ssl
import threading

GROUPS = {
    "ИИ": ["githubcopilot.com"],
    "Почта": ["account.protonmail.com", "protonmail.com"],
    "VPN": ["amnezia.org", "nordvpn.com", "torproject.org",
            "dist.torproject.org", "www.torproject.org",
            "antizapret.prostovpn.org"],
    "Блокировщики": ["adguard.com", "adblockplus.org"],
    "Хранилища": ["fex.net", "s3-1.amazonaws.com", "digitalocean.com",
                  "www.digitalocean.com", "www.hetzner.com"],
    "Торренты": ["rutracker.org", "static.rutracker.cc", "bt.t-ru.org",
                 "bt2.t-ru.org", "bt3.t-ru.org", "bt4.t-ru.org",
                 "1337x.to", "thepiratebay.org", "nnmclub.to",
                 "rutor.org", "kinozal.me", "rustorka.com",
                 "torrent.by", "booktracker.org"],
    "Кино": ["lostfilm.tv", "www.lostfilm.tv", "www.lostfilmtv5.site",
             "newstudio.tv", "hdrezka.fm", "rezka.ag", "zetflix.online",
             "hd.zetfix.online", "kinobase.org", "kinovod.net",
             "anilibria.tv", "tr.anidub.com", "hdkinoteatr.com",
             "vipdrive.net", "melord.net", "sebeanus.online",
             "saverudata.info", "searchfloor.org", "mdza.io",
             "fork.pet", "cub.red"],
    "Разработка": ["notepad-plus-plus.org", "refactoring.guru",
                   "www.grammarly.com"],
    "Образование": ["archiveofourown.org", "lib.rus.ec", "mrakopedia.net",
                    "www.wikiart.org", "znanija.com", "www.smashwords.com"],
    "Железо": ["intel.com", "arc.intel.com", "support.huawei.com",
               "ru.depositphotos.com"],
    "Медиа": ["tidal.com", "flashscore.com", "7tv.app"],
    "Разное": ["a-msedge.net", "dual-a-0001.a-msedge.net", "pcbway.ru"],
}


def probe(host, timeout=5.0):
    try:
        ip = socket.getaddrinfo(host, 443, socket.AF_INET)[0][4][0]
    except socket.gaierror:
        return "DNS", ""
    ctx = ssl.create_default_context()
    try:
        s = socket.create_connection((ip, 443), timeout=timeout)
    except (socket.timeout, TimeoutError):
        return "IP", ip
    except OSError:
        return "ERR", ip
    try:
        ctx.wrap_socket(s, server_hostname=host).close()
        return "OK", ip
    except Exception:
        return "SNI", ip
    finally:
        try:
            s.close()
        except Exception:
            pass


def main():
    all_hosts = [h for hs in GROUPS.values() for h in hs]
    res = {}
    lock = threading.Lock()

    def w(h):
        r = probe(h)
        with lock:
            res[h] = r

    ths = [threading.Thread(target=w, args=(h,)) for h in all_hosts]
    for t in ths:
        t.start()
    for t in ths:
        t.join(timeout=25)

    total = {"OK": 0, "SNI": 0, "IP": 0, "DNS": 0, "ERR": 0}
    print()
    print("=" * 66)
    for g in GROUPS:
        print("\n  " + g)
        print("  " + "-" * 62)
        for h in GROUPS[g]:
            st, ip = res.get(h, ("?", ""))
            total[st] = total.get(st, 0) + 1
            mark = "OK" if st == "OK" else "--"
            print("  %s %-38s %-5s %s" % (mark, h, st, ip))

    print()
    print("=" * 66)
    print("  всего: %d" % len(all_hosts))
    print("    доступно ......... %d" % total["OK"])
    print("    обход нужен ...... %d  (движок поможет)" % total["SNI"])
    print("    прокси нужен ..... %d" % total["IP"])
    print("    нет DNS .......... %d" % total["DNS"])
    print("=" * 66)


if __name__ == "__main__":
    main()
