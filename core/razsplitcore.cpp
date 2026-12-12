/*
 * razsplitcore.cpp — ядро движка RAZBLOCK.
 *
 * Собственная реализация десинхронизации TCP для обхода DPI.
 * Логика воспроизведена по анализу исходников nfq/desync.c (zapret),
 * режимы MULTISPLIT и FAKE.
 *
 * Основной приём — MULTISPLIT с перекрытием последовательности (seqovl):
 *
 *   оригинал:  [ ClientHello ........................ == 517 байт ]
 *   разрез в позиции pos (midsld) и перекрытие ovl:
 *
 *     сегмент 1: seq = orig_seq - ovl
 *                данные = [паттерн ovl байт] + [payload 0 .. pos)
 *                длина  = ovl + pos
 *
 *     сегмент 2: seq = orig_seq + pos
 *                данные = [payload pos .. ]
 *
 *   Стек сервера видит сегмент 1 с дублирующимся началом и принимает
 *   его как продолжение; DPI получает противоречивый поток и теряет SNI.
 *
 * Критично для работы (выяснено из darkmagic.c):
 *   - TCP timestamps и прочие опции КОПИРУЮТСЯ из оригинала;
 *   - window и флаги берутся из оригинала;
 *   - IP: DF, TOS, TTL — из оригинала; IP ID свой;
 *   - отправка через WinDivert: Outbound=1, IfIdx/SubIfIdx из пакета,
 *     флаги пересчёта контрольных сумм.
 *
 * Сборка:
 *   cl /O2 /EHsc /std:c++17 /I src\include src\razsplitcore.cpp ^
 *      /Fe:razsplitcore.exe /Fo:build\ /link build\WinDivert.lib ws2_32.lib
 */
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <string>
#include <vector>
#include <unordered_set>
#include <map>
#include <thread>
#include <sys/stat.h>
#include <ctime>

#include "windivert.h"
#include "razprofile.h"
#include "razgroups.h"
#include "razquic.h"
#include "razstrategy.h"
#include "razstore.h"
#include "razactions.h"

// ------------------------------------------------------------------ конфиг
/*
 * Параметры движка.
 *
 * ДВИЖОК НЕ СОДЕРЖИТ ЗНАЧЕНИЙ ОБХОДА. Всё читается из config\engine.json.
 * Значения по умолчанию ниже — только на случай, если файл отсутствует
 * или в нём не указано поле.
 */
struct PortRange { int from; int to; };

/* Перенаправление адреса: заблокированная подсеть -> рабочий адрес. */
struct RedirectRule {
    unsigned from_net;   // адрес подсети
    int      from_bits;  // маска
    unsigned to_ip;      // куда перенаправлять
    std::vector<int> ports;
};
struct NetRange  { unsigned net; int bits; };

struct Config {
    // --- TCP ---
    unsigned short port = 443;
    std::string hosts;
    std::string hosts_exclude;
    std::string ipset;
    std::string pattern_file;

    // --- фейки ---
    int fake_ttl = 8;
    int fake_repeats = 6;
    int autottl = 2;
    int cutoff = 0;
    char fake_sni[256] = "www.google.com";

    // --- UDP ---
    bool enable_quic = true;
    bool enable_voice = true;
    std::string quic_pattern;
    int udp_repeats = 6;
    int udp_autottl = 2;
    int udp_cutoff = 0;
    std::vector<PortRange> voice_ports;
    std::vector<NetRange> voice_nets;
    std::vector<int> exclude_ports;
    std::vector<RedirectRule> redirects;
    std::string voice_ports_text;     // для лога

    // --- прочее ---
    int split_pos = -2;
    int seqovl = 568;
    int seqovl_mode = 1;
    std::string seqovl_pattern;
    bool use_fake = true;
    bool use_split = true;
    bool ipid_zero = false;
    bool verbose = false;
    std::string quic_template;
    std::string profile_name;
};

/*
 * Читает config\engine.json.
 * Возвращает false, если файла нет (тогда работают значения по умолчанию).
 */

/*
 * Находит закрывающую скобку для открывающей на позиции open,
 * учитывая вложенность. Нужна для разбора массивов, внутри
 * которых есть другие массивы (например "ports": [443]).
 */
static size_t find_matching(const std::string &s, size_t open,
                            char oc = '[', char cc = ']') {
    int depth = 0;
    bool inStr = false;
    for (size_t i = open; i < s.size(); i++) {
        char c = s[i];
        if (c == '\\' && inStr) { i++; continue; }
        if (c == '"') { inStr = !inStr; continue; }
        if (inStr) continue;
        if (c == oc) depth++;
        else if (c == cc) {
            depth--;
            if (depth == 0) return i;
        }
    }
    return std::string::npos;
}

static bool load_engine_json(Config &cfg, const std::string &path) {
    std::ifstream f(path);
    if (!f) return false;
    std::stringstream ss;
    ss << f.rdbuf();
    std::string txt = ss.str();

    // убираем комментарии-строки
    std::string clean;
    {
        std::stringstream in(txt);
        std::string line;
        while (std::getline(in, line)) {
            size_t b = line.find_first_not_of(" \t\r");
            if (b != std::string::npos && line[b] == '#') continue;
            clean += line + "\n";
        }
    }

    auto num = [&](const std::string &key, int def, const std::string &from) -> int {
        std::string v = ra::field(clean, key, from);
        if (v.empty()) return def;
        return atoi(v.c_str());
    };
    auto str = [&](const std::string &key, const std::string &def,
                   const std::string &from) -> std::string {
        std::string v = ra::field(clean, key, from);
        return v.empty() ? def : v;
    };
    auto boolean = [&](const std::string &key, bool def, const std::string &from) -> bool {
        std::string v = ra::field(clean, key, from);
        if (v.empty()) return def;
        return v == "true";
    };

    // --- tcp ---
    cfg.port = (unsigned short)num("port", cfg.port, "tcp");
    cfg.pattern_file = str("pattern", "patterns/tls_google.bin", "tcp");
    {
        std::string fs = str("fake_sni", "", "tcp");
        if (!fs.empty()) strncpy_s(cfg.fake_sni, fs.c_str(), 255);
    }

    // --- fake ---
    cfg.fake_ttl = num("ttl", cfg.fake_ttl, "fake");
    cfg.fake_repeats = num("repeats", cfg.fake_repeats, "fake");
    cfg.autottl = num("autottl", cfg.autottl, "fake");
    cfg.cutoff = num("cutoff", cfg.cutoff, "fake");

    // --- udp ---
    cfg.enable_voice = boolean("enabled", true, "udp");
    cfg.enable_quic = boolean("quic", true, "udp");
    cfg.quic_pattern = str("quic_pattern", "patterns/quic_google.bin", "udp");
    cfg.udp_repeats = num("repeats", cfg.udp_repeats, "udp");
    cfg.udp_autottl = num("autottl", cfg.udp_autottl, "udp");
    cfg.udp_cutoff = num("cutoff", cfg.udp_cutoff, "udp");

    // порты голоса: массив { "from": N, "to": M }
    {
        size_t pa = clean.find("\"ports\"");
        if (pa != std::string::npos) {
            size_t arr = clean.find('[', pa);
            size_t end = clean.find(']', arr);
            if (arr != std::string::npos && end != std::string::npos) {
                std::string body = clean.substr(arr, end - arr);
                size_t i = 0;
                cfg.voice_ports.clear();
                cfg.voice_ports_text.clear();
                while ((i = body.find('{', i)) != std::string::npos) {
                    size_t e = body.find('}', i);
                    if (e == std::string::npos) break;
                    std::string o = body.substr(i, e - i + 1);
                    int a = atoi(ra::field(o, "from").c_str());
                    int b = atoi(ra::field(o, "to").c_str());
                    if (a > 0 && b >= a) {
                        cfg.voice_ports.push_back({a, b});
                        if (!cfg.voice_ports_text.empty()) cfg.voice_ports_text += ",";
                        cfg.voice_ports_text += std::to_string(a) + "-" + std::to_string(b);
                    }
                    i = e + 1;
                }
            }
        }
    }
    // сети голоса: массив { "net": "a.b.c.d", "bits": N }
    {
        size_t na = clean.find("\"nets\"");
        if (na != std::string::npos) {
            size_t arr = clean.find('[', na);
            size_t end = clean.find(']', arr);
            if (arr != std::string::npos && end != std::string::npos) {
                std::string body = clean.substr(arr, end - arr);
                size_t i = 0;
                cfg.voice_nets.clear();
                while ((i = body.find('{', i)) != std::string::npos) {
                    size_t e = body.find('}', i);
                    if (e == std::string::npos) break;
                    std::string o = body.substr(i, e - i + 1);
                    std::string n = ra::field(o, "net");
                    int bits = atoi(ra::field(o, "bits").c_str());
                    unsigned a, b, c, d;
                    if (!n.empty() && sscanf(n.c_str(), "%u.%u.%u.%u", &a, &b, &c, &d) == 4) {
                        cfg.voice_nets.push_back({(a << 24) | (b << 16) | (c << 8) | d, bits});
                    }
                    i = e + 1;
                }
            }
        }
    }
    // исключаемые порты (NTP, DNS и т.п.)
    {
        size_t ea = clean.find("\"exclude_ports\"");
        if (ea != std::string::npos) {
            size_t arr = clean.find('[', ea);
            size_t end = clean.find(']', arr);
            if (arr != std::string::npos && end != std::string::npos) {
                std::string body = clean.substr(arr, end - arr);
                size_t i = 0;
                cfg.exclude_ports.clear();
                while ((i = body.find('{', i)) != std::string::npos) {
                    size_t e = body.find('}', i);
                    if (e == std::string::npos) break;
                    std::string o = body.substr(i, e - i + 1);
                    int p = atoi(ra::field(o, "port").c_str());
                    if (p > 0) cfg.exclude_ports.push_back(p);
                    i = e + 1;
                }
            }
        }
    }

    // перенаправление IP
    {
        size_t ra_ = clean.find("\"ip_redirect\"");
        if (ra_ != std::string::npos) {
            size_t arr = clean.find('[', ra_);
            size_t end = find_matching(clean, arr);
            if (arr != std::string::npos && end != std::string::npos) {
                std::string body = clean.substr(arr, end - arr);
                size_t i = 0;
                cfg.redirects.clear();
                while ((i = body.find('{', i)) != std::string::npos) {
                    size_t e = body.find('}', i);
                    if (e == std::string::npos) break;
                    std::string o = body.substr(i, e - i + 1);
                    std::string fn = ra::field(o, "from");
                    std::string tn = ra::field(o, "to");
                    RedirectRule rr;
                    rr.from_bits = 32;
                    rr.from_net = 0;
                    rr.to_ip = 0;
                    // from может быть a.b.c.d/N
                    {
                        std::string net = fn;
                        size_t sl = net.find('/');
                        if (sl != std::string::npos) {
                            rr.from_bits = atoi(net.substr(sl + 1).c_str());
                            net = net.substr(0, sl);
                        }
                        unsigned a, b, c, dd;
                        if (sscanf(net.c_str(), "%u.%u.%u.%u", &a, &b, &c, &dd) == 4)
                            rr.from_net = (a << 24) | (b << 16) | (c << 8) | dd;
                    }
                    {
                        unsigned a, b, c, dd;
                        if (sscanf(tn.c_str(), "%u.%u.%u.%u", &a, &b, &c, &dd) == 4)
                            rr.to_ip = (a << 24) | (b << 16) | (c << 8) | dd;
                    }
                    rr.ports.push_back(443);   // по умолчанию 443
                    if (rr.from_net && rr.to_ip) cfg.redirects.push_back(rr);
                    i = e + 1;
                }
            }
        }
    }
    printf("[razsplitcore] правил перенаправления: %zu\n", cfg.redirects.size());
    return true;
}

static HANDLE g_wd = INVALID_HANDLE_VALUE;
static bool g_verbose = false;
static unsigned long long g_count = 0;

// ------------------------------------------------------------------ списки
struct Domains {
    std::unordered_set<std::string> exact, suffix;
    void load(const char *path) {
        FILE *f = fopen(path, "r");
        if (!f) return;
        char line[512];
        while (fgets(line, sizeof(line), f)) {
            std::string s(line);
            size_t h = s.find('#');
            if (h != std::string::npos) s = s.substr(0, h);
            size_t b = s.find_first_not_of(" \t\r\n");
            if (b == std::string::npos) continue;
            s = s.substr(b);
            while (!s.empty() && isspace((unsigned char)s.back())) s.pop_back();
            for (auto &c : s) c = (char)tolower((unsigned char)c);
            if (s.empty()) continue;
            if (s[0] == '^') exact.insert(s.substr(1));
            else suffix.insert(s);
        }
        fclose(f);
    }
    bool match(const std::string &host) const {
        std::string h(host);
        for (auto &c : h) c = (char)tolower((unsigned char)c);
        if (exact.count(h)) return true;
        for (const auto &d : suffix) {
            if (h.size() >= d.size() && h.compare(h.size() - d.size(), d.size(), d) == 0)
                if (h.size() == d.size() || h[h.size() - d.size() - 1] == '.') return true;
        }
        return false;
    }
};

struct IpRanges {
    struct R { unsigned lo, hi; };
    std::vector<R> v;
    static unsigned ip2u(const char *s) {
        unsigned a, b, c, d;
        if (sscanf(s, "%u.%u.%u.%u", &a, &b, &c, &d) != 4) return 0;
        return (a << 24) | (b << 16) | (c << 8) | d;
    }
    void add(const char *cidr) {
        char buf[64];
        strncpy_s(buf, cidr, sizeof(buf) - 1);
        int bits = 32;
        char *sl = strchr(buf, '/');
        if (sl) { *sl = 0; bits = atoi(sl + 1); }
        if (bits < 0 || bits > 32) return;
        unsigned base = ip2u(buf);
        unsigned mask = bits == 0 ? 0u : (0xFFFFFFFFu << (32 - bits));
        v.push_back({base & mask, (base & mask) | (~mask)});
    }
    void load(const char *path) {
        FILE *f = fopen(path, "r");
        if (!f) return;
        char line[256];
        while (fgets(line, sizeof(line), f)) {
            std::string s(line);
            size_t h = s.find('#');
            if (h != std::string::npos) s = s.substr(0, h);
            size_t b = s.find_first_not_of(" \t\r\n");
            if (b == std::string::npos) continue;
            s = s.substr(b);
            while (!s.empty() && isspace((unsigned char)s.back())) s.pop_back();
            if (s.empty()) continue;
            if (s.find('/') == std::string::npos) s += "/32";
            add(s.c_str());
        }
        fclose(f);
    }
    bool match(unsigned ip) const {
        for (const auto &r : v) if (ip >= r.lo && ip <= r.hi) return true;
        return false;
    }
};

// ------------------------------------------------------------------ разбор
struct Pkt {
    const unsigned char *raw;
    size_t len;
    size_t ihl, tcp, thl, total;
    bool ok;
};

static Pkt dissect(const unsigned char *p, size_t len) {
    Pkt d{p, len, 0, 0, 0, 0, false};
    if (len < 40 || (p[0] >> 4) != 4) return d;
    d.ihl = (p[0] & 0x0F) * 4;
    if (d.ihl < 20 || d.ihl + 20 > len) return d;
    d.tcp = d.ihl;
    d.thl = (p[d.tcp + 12] >> 4) * 4;
    if (d.thl < 20 || d.tcp + d.thl > len) return d;
    d.total = (size_t)((p[2] << 8) | p[3]);
    if (d.total > len || d.total < d.tcp + d.thl) return d;
    d.ok = true;
    return d;
}

static int find_sni(const unsigned char *pl, size_t len, std::string &sni) {
    if (len < 50 || pl[0] != 0x16 || pl[5] != 0x01) return -1;
    size_t p = 43;
    if (p >= len) return -1;
    p += 1 + pl[p];
    if (p + 2 > len) return -1;
    p += 2 + ((pl[p] << 8) | pl[p + 1]);
    if (p >= len) return -1;
    p += 1 + pl[p];
    if (p + 2 > len) return -1;
    size_t tot = (size_t)((pl[p] << 8) | pl[p + 1]);
    p += 2;
    size_t end = p + tot;
    if (end > len) end = len;
    while (p + 4 <= end) {
        unsigned t = (pl[p] << 8) | pl[p + 1];
        unsigned l = (pl[p + 2] << 8) | pl[p + 3];
        if (t == 0) {
            if (p + 9 > len) return -1;
            unsigned nl = (pl[p + 7] << 8) | pl[p + 8];
            size_t off = p + 9;
            if (off + nl <= len && nl > 0 && nl < 256) {
                sni.assign((const char *)pl + off, nl);
                return (int)off;
            }
        }
        p += 4 + l;
    }
    return -1;
}

// смещение TCP-опции (возвращает указатель внутри сегмента или nullptr)
static const unsigned char *find_tcp_opt(const unsigned char *seg, size_t thl, unsigned kind) {
    size_t p = 20;
    while (p < thl) {
        unsigned k = seg[p];
        if (k == 0) break;
        if (k == 1) { p++; continue; }
        if (p + 1 >= thl) break;
        unsigned l = seg[p + 1];
        if (l < 2) break;
        if (k == kind && p + l <= thl) return seg + p;
        p += l;
    }
    return nullptr;
}

// ------------------------------------------------------------------ сборка
static unsigned short csum(const unsigned char *d, size_t n) {
    unsigned long s = 0;
    for (size_t i = 0; i + 1 < n; i += 2) s += (unsigned short)((d[i] << 8) | d[i + 1]);
    if (n & 1) s += (unsigned short)(d[n - 1] << 8);
    while (s >> 16) s = (s & 0xFFFF) + (s >> 16);
    return (unsigned short)(~s & 0xFFFF);
}

/*
 * Собирает TCP-сегмент по образцу prepare_tcp_segment из darkmagic.c:
 * заголовки берутся из оригинала, timestamps/MSS/SACK/scale копируются.
 */
static std::vector<unsigned char> build_segment(const unsigned char *orig, const Pkt &d,
                                               unsigned seq, const unsigned char *data, size_t dlen) {
    const unsigned char *otcp = orig + d.tcp;
    size_t otcp_opts = d.thl - 20;

    // --- опции оригинального TCP ---
    std::vector<unsigned char> opts;
    if (const unsigned char *ts = find_tcp_opt(otcp, d.thl, 8)) opts.insert(opts.end(), ts, ts + 10);
    if (const unsigned char *mss = find_tcp_opt(otcp, d.thl, 2)) opts.insert(opts.end(), mss, mss + 4);
    if (const unsigned char *sc = find_tcp_opt(otcp, d.thl, 3)) opts.insert(opts.end(), sc, sc + 3);
    while (opts.size() % 4) opts.push_back(1);
    (void)otcp_opts;

    size_t thl = 20 + opts.size();
    size_t total = d.ihl + thl + dlen;
    std::vector<unsigned char> pkt(total);

    // --- IP-заголовок из оригинала ---
    memcpy(pkt.data(), orig, d.ihl);
    pkt[2] = (unsigned char)(total >> 8);
    pkt[3] = (unsigned char)(total & 0xFF);
    pkt[10] = pkt[11] = 0;
    unsigned short ipc = csum(pkt.data(), d.ihl);
    pkt[10] = (unsigned char)(ipc >> 8);
    pkt[11] = (unsigned char)(ipc & 0xFF);

    // --- TCP-заголовок ---
    unsigned char *tcp = pkt.data() + d.tcp;
    memcpy(tcp, otcp, 20);
    tcp[4] = (unsigned char)(seq >> 24);
    tcp[5] = (unsigned char)(seq >> 16);
    tcp[6] = (unsigned char)(seq >> 8);
    tcp[7] = (unsigned char)(seq);
    tcp[12] = (unsigned char)((thl / 4) << 4);
    tcp[16] = tcp[17] = 0;
    memcpy(pkt.data() + d.tcp + 20, opts.data(), opts.size());
    memcpy(pkt.data() + d.tcp + thl, data, dlen);

    // --- TCP checksum ---
    std::vector<unsigned char> pseudo;
    pseudo.insert(pseudo.end(), pkt.begin() + 12, pkt.begin() + 20);
    pseudo.push_back(0); pseudo.push_back(6);
    unsigned tl = (unsigned)(total - d.ihl);
    pseudo.push_back((unsigned char)(tl >> 8));
    pseudo.push_back((unsigned char)(tl & 0xFF));
    pseudo.insert(pseudo.end(), pkt.begin() + d.ihl, pkt.end());
    unsigned short tc = csum(pseudo.data(), pseudo.size());
    tcp[16] = (unsigned char)(tc >> 8);
    tcp[17] = (unsigned char)(tc & 0xFF);
    return pkt;
}

static bool send_raw(const std::vector<unsigned char> &pkt, unsigned ifidx, unsigned subif, int ttl = -1, bool ipid0 = false) {
    std::vector<unsigned char> b(pkt);
    Pkt d = dissect(b.data(), b.size());
    if (!d.ok) return false;
    if (ipid0) { b[4] = 0; b[5] = 0; }
    if (ttl >= 0) b[8] = (unsigned char)ttl;
    if (ipid0 || ttl >= 0) {
        b[10] = b[11] = 0;
        unsigned short c = csum(b.data(), d.ihl);
        b[10] = (unsigned char)(c >> 8);
        b[11] = (unsigned char)(c & 0xFF);
    }
    WINDIVERT_ADDRESS wa;
    memset(&wa, 0, sizeof(wa));
    wa.Outbound = 1;
    wa.IPChecksum = 1;
    wa.TCPChecksum = 1;
    wa.UDPChecksum = 1;
    wa.Network.IfIdx = ifidx;
    wa.Network.SubIfIdx = subif;
    return WinDivertSend(g_wd, b.data(), (UINT)b.size(), nullptr, &wa) != 0;
}

// ------------------------------------------------------------------ паттерн
/*
 * Кэш паттернов.
 *
 * Раньше каждое действие читало файл паттерна с диска НА КАЖДЫЙ ПАКЕТ —
 * при сотнях соединений это десятки тысяч fopen в секунду.
 * Теперь файл читается один раз, дальше берётся из памяти.
 */
static std::map<std::string, std::vector<unsigned char>> g_pattern_cache;

static const std::vector<unsigned char> &cached_pattern(const std::string &path) {
    static const std::vector<unsigned char> empty;
    if (path.empty()) return empty;
    auto it = g_pattern_cache.find(path);
    if (it != g_pattern_cache.end()) return it->second;
    std::vector<unsigned char> p;
    FILE *f = fopen(path.c_str(), "rb");
    if (f) {
        unsigned char buf[9216];
        size_t n = fread(buf, 1, sizeof(buf), f);
        fclose(f);
        p.assign(buf, buf + n);
    }
    auto ins = g_pattern_cache.emplace(path, std::move(p));
    return ins.first->second;
}

static std::vector<unsigned char> load_pattern(const std::string &path) {
    std::vector<unsigned char> p;
    if (path.empty()) return p;
    FILE *f = fopen(path.c_str(), "rb");
    if (!f) return p;
    unsigned char buf[9216];
    size_t n = fread(buf, 1, sizeof(buf), f);
    fclose(f);
    p.assign(buf, buf + n);
    return p;
}

static void fill_pattern(unsigned char *dst, size_t len, const std::vector<unsigned char> &pat) {
    if (pat.empty()) { memset(dst, 0, len); return; }
    for (size_t i = 0; i < len; i++) dst[i] = pat[i % pat.size()];
}

// ------------------------------------------------------------------ логика
static int midsld_offset(const std::string &sni) {
    std::vector<std::string> parts;
    std::string cur;
    for (char c : sni) { if (c == '.') { parts.push_back(cur); cur.clear(); } else cur.push_back(c); }
    parts.push_back(cur);
    if (parts.size() < 2) return -1;
    const std::string &sld = parts[parts.size() - 2];
    size_t idx = sni.find(sld);
    if (idx == std::string::npos) return -1;
    return (int)(idx + sld.size() / 2);
}

struct Runtime {
    Config cfg;
    Domains hosts, host_excl;
    IpRanges ips, ips_excl;
    std::vector<unsigned char> pattern;
    std::vector<unsigned char> quic_template;

    StrategyStore strategies;
    GroupStore groups;              // правила по группам доменов
};

/*
 * Стратегия для конкретного SNI: сначала ищем группу, если нет —
 * используем профиль по умолчанию из Config.
 */
static void effective(const Runtime &rt, const std::string &sni,
                      int &split_pos, int &seqovl, int &mode,
                      bool &use_fake, std::string &fake_sni, int &fake_ttl,
                      bool &ip_id_zero) {
    split_pos = rt.cfg.split_pos;
    seqovl = rt.cfg.seqovl;
    mode = rt.cfg.seqovl_mode;
    use_fake = rt.cfg.use_fake;
    fake_sni = rt.cfg.fake_sni;
    fake_ttl = rt.cfg.fake_ttl;
    ip_id_zero = rt.cfg.ipid_zero;

    const GroupRule *g = rt.groups.find(sni);
    if (g) {
        split_pos = g->split_pos;
        seqovl = g->seqovl;
        mode = g->mode;
        use_fake = g->fake;
        if (!g->fake_sni.empty()) fake_sni = g->fake_sni;
        fake_ttl = g->fake_ttl;
        ip_id_zero = g->ip_id_zero;
    }
}

/*
 * Исполнение стратегии по шагам.
 * Возвращает true, если оригинал надо отбросить (был шаг drop).
 *
 * Каждый шаг независим — так новые приёмы добавляются в JSON,
 * а не в код.
 */
/*
 * run_steps — исполнение стратегии по шагам.
 *
 * Возвращает true, если оригинал надо отбросить.
 * Все приёмы собраны здесь, чтобы порядок шагов из JSON
 * исполнялся буквально.
 */

/*
 * fooling=ts — портит метку TCP timestamp (TSval - 600000).
 *
 * Зачем: сервер отбрасывает такой фейк, а DPI принимает его за
 * настоящее начало соединения и теряет реальный ClientHello.
 * Эталонный движок использует этот приём для всех доменов Google,
 * включая i.ytimg.com (превью YouTube).
 *
 * Возвращает true, если timestamp найден и испорчен.
 */
static bool spoof_tcp_timestamp(std::vector<unsigned char> &pkt, size_t tcp_off,
                                size_t thl, int delta) {
    if (thl <= 20) return false;
    size_t opt = tcp_off + 20;
    size_t end = tcp_off + thl;
    size_t i = opt;
    while (i < end) {
        unsigned char kind = pkt[i];
        if (kind == 0) break;                 // EOL
        if (kind == 1) { i++; continue; }     // NOP
        if (i + 1 >= end) break;
        unsigned char len = pkt[i + 1];
        if (len < 2 || i + len > end) break;
        if (kind == 8 && len >= 10) {
            // TSval: 4 байта, TSecr: 4 байта
            unsigned long long tsval = ((unsigned long long)pkt[i+2] << 24) |
                                       ((unsigned long long)pkt[i+3] << 16) |
                                       ((unsigned long long)pkt[i+4] << 8) |
                                        (unsigned long long)pkt[i+5];
            long long nv = (long long)tsval + (long long)delta;
            if (nv < 0) nv = 0;
            pkt[i+2] = (unsigned char)((nv >> 24) & 0xFF);
            pkt[i+3] = (unsigned char)((nv >> 16) & 0xFF);
            pkt[i+4] = (unsigned char)((nv >> 8) & 0xFF);
            pkt[i+5] = (unsigned char)(nv & 0xFF);
            return true;
        }
        i += len;
    }
    return false;
}


/*
 * Подмена адреса назначения: если пакет идёт на заблокированную подсеть,
 * направляем его на рабочий адрес из config/engine.json.
 *
 * Ответы возвращаются автоматически: NAT на стороне Windows помнит
 * исходное соединение. Для приложения всё прозрачно — имя в TLS
 * остаётся прежним, сертификат подходит.
 *
 * Возвращает true, если адрес заменён.
 */
static bool apply_redirect(unsigned char *pkt, size_t len, Runtime &rt,
                           bool verbose) {
    if (len < 40) return false;
    unsigned src = ((unsigned)pkt[12] << 24) | ((unsigned)pkt[13] << 16) |
                   ((unsigned)pkt[14] << 8) | pkt[15];
    unsigned dst = ((unsigned)pkt[16] << 24) | ((unsigned)pkt[17] << 16) |
                   ((unsigned)pkt[18] << 8) | pkt[19];

    /*
     * Обратное направление: пакет идёт ОТ перенаправленного адреса —
     * возвращаем исходный адрес, чтобы клиент принял ответ.
     */
    for (const RedirectRule &rr : rt.cfg.redirects) {
        if (src == rr.to_ip) {
            unsigned back = rr.from_net;
            pkt[12] = (unsigned char)((back >> 24) & 0xFF);
            pkt[13] = (unsigned char)((back >> 16) & 0xFF);
            pkt[14] = (unsigned char)((back >> 8) & 0xFF);
            pkt[15] = (unsigned char)(back & 0xFF);
            // пересчёт IP-суммы
            unsigned char *p = pkt;
            p[10] = p[11] = 0;
            unsigned s = 0;
            for (int k = 0; k < 20; k += 2)
                s += ((unsigned)p[k] << 8) | p[k + 1];
            while (s >> 16) s = (s & 0xFFFF) + (s >> 16);
            unsigned short cs = (unsigned short)(~s);
            p[10] = (unsigned char)(cs >> 8);
            p[11] = (unsigned char)(cs & 0xFF);
            return true;
        }
    }

    for (const RedirectRule &rr : rt.cfg.redirects) {
        unsigned mask = (rr.from_bits <= 0) ? 0u
                        : (0xFFFFFFFFu << (32 - rr.from_bits));
        if ((dst & mask) != (rr.from_net & mask)) continue;

        pkt[16] = (unsigned char)((rr.to_ip >> 24) & 0xFF);
        pkt[17] = (unsigned char)((rr.to_ip >> 16) & 0xFF);
        pkt[18] = (unsigned char)((rr.to_ip >> 8) & 0xFF);
        pkt[19] = (unsigned char)(rr.to_ip & 0xFF);

        // IP-сумма
        unsigned char *p = pkt;
        p[10] = p[11] = 0;
        unsigned s = 0;
        for (int k = 0; k < 20; k += 2)
            s += ((unsigned)p[k] << 8) | p[k + 1];
        while (s >> 16) s = (s & 0xFFFF) + (s >> 16);
        unsigned short cs = (unsigned short)(~s);
        p[10] = (unsigned char)(cs >> 8);
        p[11] = (unsigned char)(cs & 0xFF);

        /*
         * КРИТИЧНО: TCP-контрольная сумма покрывает IP-адреса,
         * после подмены она неверна — пересчитываем, иначе сервер
         * отбросит пакет.
         */
        size_t ihl2 = (pkt[0] & 0x0F) * 4;
        if (len >= ihl2 + 20 && pkt[9] == 6) {
            size_t tcp = ihl2;
            size_t thl2 = (pkt[tcp + 12] >> 4) * 4;
            size_t tlen = ((size_t)pkt[2] << 8 | pkt[3]) - ihl2;
            if (thl2 >= 20 && tlen >= thl2 && tcp + tlen <= len) {
                pkt[tcp + 16] = pkt[tcp + 17] = 0;
                unsigned sum2 = 0;
                // псевдозаголовок: src, dst, proto, длина
                for (int k = 12; k < 20; k += 2)
                    sum2 += ((unsigned)pkt[k] << 8) | pkt[k + 1];
                sum2 += 6;
                sum2 += (unsigned)tlen;
                for (size_t k = 0; k < tlen; k += 2) {
                    unsigned hi = pkt[tcp + k];
                    unsigned lo = (k + 1 < tlen) ? pkt[tcp + k + 1] : 0;
                    sum2 += (hi << 8) | lo;
                }
                while (sum2 >> 16) sum2 = (sum2 & 0xFFFF) + (sum2 >> 16);
                unsigned short cs2 = (unsigned short)(~sum2);
                pkt[tcp + 16] = (unsigned char)(cs2 >> 8);
                pkt[tcp + 17] = (unsigned char)(cs2 & 0xFF);
            }
        }

        if (verbose)
            printf("[razsplitcore] перенаправление: %u.%u.%u.%u -> %u.%u.%u.%u\n",
                   (dst >> 24) & 0xFF, (dst >> 16) & 0xFF, (dst >> 8) & 0xFF, dst & 0xFF,
                   (rr.to_ip >> 24) & 0xFF, (rr.to_ip >> 16) & 0xFF,
                   (rr.to_ip >> 8) & 0xFF, rr.to_ip & 0xFF);
        return true;
    }
    return false;
}


/*
 * STUN — протокол установки соединения (WebRTC, Discord, Google Meet).
 * Это НЕ голос: 20-байтовые пакеты с magic cookie 0x2112A442.
 *
 * Зачем различать: на реальном трафике видно, что из портов
 * «голосового» диапазона 90% — это STUN и служебка. Слать на них
 * фейки бессмысленно (соединение уже установлено) и вредно —
 * тратится CPU и портятся чужие соединения.
 *
 * Возвращает true, если пакет — STUN.
 */
static bool is_stun_payload(const unsigned char *pl, size_t n) {
    if (n < 20) return false;
    if (pl[0] & 0xC0) return false;              // старшие 2 бита = 0
    if (pl[4] != 0x21 || pl[5] != 0x12 ||
        pl[6] != 0xA4 || pl[7] != 0x42) return false;   // magic cookie
    // mlen — длина данных ПОСЛЕ 20-байтового заголовка
    unsigned mlen = ((unsigned)pl[2] << 8) | pl[3];
    if (mlen + 20 > n) return false;             // пакет короче, чем заявлено
    return true;
}

static bool run_steps(const Strategy &st, unsigned char *pkt, size_t plen,
                      const Pkt &d, const unsigned char *pl, int sni_off,
                      const std::string &sni, unsigned ifi, unsigned subi,
                      Runtime &rt) {
    unsigned seq = ((unsigned)pkt[d.tcp + 4] << 24) | ((unsigned)pkt[d.tcp + 5] << 16) |
                   ((unsigned)pkt[d.tcp + 6] << 8) | pkt[d.tcp + 7];
    unsigned ack = ((unsigned)pkt[d.tcp + 8] << 24) | ((unsigned)pkt[d.tcp + 9] << 16) |
                   ((unsigned)pkt[d.tcp + 10] << 8) | pkt[d.tcp + 11];
    unsigned char ttl_orig = pkt[8];
    unsigned char tos = pkt[1];

    bool drop_orig = false;
    bool sent_any = false;

    // ---- локальные помощники ----
    auto send = [&](const std::vector<unsigned char> &p, int ttl = -1, bool ipid0 = false) {
        if (p.empty()) return;
        send_raw(p, ifi, subi, ttl, ipid0 || rt.cfg.ipid_zero);
        sent_any = true;
    };

    // позиция разреза внутри payload
    auto resolve_pos = [&](const std::string &at, size_t len) -> size_t {
        if (at == "midsld") {
            int rel = midsld_offset(sni);
            return (rel >= 0 && sni_off >= 0) ? (size_t)(sni_off + rel)
                                              : (size_t)(sni_off > 0 ? sni_off : 1);
        }
        if (at == "sni") return (size_t)(sni_off > 0 ? sni_off : 1);
        if (at == "endhost") return (size_t)(sni_off + (int)sni.size());
        int v = atoi(at.c_str());
        return (v > 0) ? (size_t)v : (size_t)1;
    };

    // собрать сегмент с паттерном перед данными
    auto make_seg = [&](const unsigned char *data, size_t dlen,
                        unsigned s_seq, int ovl, const std::string &pattern,
                        std::vector<unsigned char> &out) -> bool {
        std::vector<unsigned char> buf;
        if (ovl > 0) {
            std::vector<unsigned char> pat;
            if (!pattern.empty()) { const auto &cp = cached_pattern(pattern); pat = cp; }
            if (pat.empty()) pat = rt.pattern;
            buf.resize((size_t)ovl + dlen);
            fill_pattern(buf.data(), (size_t)ovl, pat);
            memcpy(buf.data() + ovl, data, dlen);
            out = build_segment(pkt, d, s_seq, buf.data(), buf.size());
        } else {
            out = build_segment(pkt, d, s_seq, data, dlen);
        }
        return true;
    };

    for (const Step &s : st.steps) {
        if (!s.enabled) continue;
        if (!action_supported(s.action)) {
            if (g_verbose)
                printf("[razsplitcore] неизвестный приём: %s\n", s.action.c_str());
            continue;
        }

        // ======================= ipid =======================
        if (s.action == "ipid") {
            continue;   // применяется при каждой отправке через send_raw
        }

        // ======================= fake =======================
        /*
         * Фейковый ClientHello с чужим SNI.
         * Уходит с малым TTL: DPI видит, сервер нет.
         */
        if (s.action == "fake" || s.action == "fakeknown") {
            std::vector<unsigned char> fake;
            if (s.from == "copy") {
                fake.assign(pl, pl + plen);
            } else if (!s.pattern.empty()) {
                fake = cached_pattern(s.pattern);
            }
            if (fake.empty()) fake = rt.pattern;
            if (fake.empty()) continue;

            std::string target = s.sni.empty() ? rt.cfg.fake_sni : s.sni;
            if (!target.empty()) {
                static const std::string probe = "www.google.com";
                if (target.size() == probe.size()) {
                    for (size_t i = 0; i + target.size() <= fake.size(); i++) {
                        if (memcmp(&fake[i], probe.data(), probe.size()) == 0) {
                            memcpy(&fake[i], target.data(), target.size());
                            break;
                        }
                    }
                }
            }
            std::vector<unsigned char> fake_seg =
                build_segment(pkt, d, seq, fake.data(), fake.size());
            /*
             * fooling=ts: портим timestamp, чтобы DPI принял фейк
             * за настоящее соединение. Управляется полем "fooling":"ts"
             * в файле стратегии.
             */
            if (s.fooling_ts && fake_seg.size() > d.tcp + d.thl) {
                Pkt fd = dissect(fake_seg.data(), (UINT)fake_seg.size());
                if (fd.ok) spoof_tcp_timestamp(fake_seg, fd.tcp, fd.thl, -600000);
            }
            send(fake_seg, s.ttl);
            continue;
        }

        // ======================= fakedsplit =======================
        /*
         * Фейковый сегмент (с чужим паттерном) + настоящий разрез:
         * DPI получает фейк, сервер — правильный поток.
         */
        if (s.action == "fakedsplit") {
            // 1) фейк с паттерном, малый TTL
            std::vector<unsigned char> fp = rt.pattern;
            if (!s.pattern.empty()) {
                const std::vector<unsigned char> &p2 = cached_pattern(s.pattern);
                if (!p2.empty()) fp = p2;
            }
            if (!fp.empty()) {
                send(build_segment(pkt, d, seq, fp.data(), fp.size()), s.ttl);
            }
            // 2) настоящий разрез
            size_t pos = resolve_pos(s.at, plen);
            if (pos == 0 || pos >= plen) continue;
            std::vector<unsigned char> seg;
            if (s.to == "end")
                make_seg(pl + pos, plen - pos, seq + (unsigned)pos, 0, "", seg);
            else
                make_seg(pl, pos, seq, 0, "", seg);
            send(seg);
            continue;
        }

        // ======================= syndata =======================
        /*
         * Данные внутри SYN: DPI может принять за начало данных
         * и потерять настоящий ClientHello.
         */
        if (s.action == "syndata") {
            std::vector<unsigned char> fake = rt.pattern;
            if (!s.pattern.empty()) {
                const std::vector<unsigned char> &p2 = cached_pattern(s.pattern);
                if (!p2.empty()) fake = p2;
            }
            if (fake.empty()) continue;
            std::vector<unsigned char> seg = build_segment(pkt, d, seq, fake.data(), fake.size());
            seg[d.tcp + 13] = RB_TH_SYN;    // флаги: только SYN
            seg[d.tcp + 4] = seg[d.tcp + 5] = seg[d.tcp + 6] = seg[d.tcp + 7] = 0;
            send(seg, s.ttl);
            continue;
        }

        // ======================= synack =======================
        /*
         * Фейковый SYN-ACK «от сервера»: сбрасывает таблицу
         * состояния DPI для этого соединения.
         */
        if (s.action == "synack") {
            unsigned char empty = 0;
            std::vector<unsigned char> seg = build_segment(pkt, d, seq, &empty, 0);
            seg[d.tcp + 8]  = (unsigned char)((seq + 1) >> 24);
            seg[d.tcp + 9]  = (unsigned char)((seq + 1) >> 16);
            seg[d.tcp + 10] = (unsigned char)((seq + 1) >> 8);
            seg[d.tcp + 11] = (unsigned char)((seq + 1));
            seg[d.tcp + 13] = RB_TH_SYN | RB_TH_ACK;
            send(seg, s.ttl);
            continue;
        }

        // ======================= rstack =======================
        /*
         * RST с неверным ACK: DPI закрывает поток по RST,
         * а настоящий TCP-стек его игнорирует (ACK не подходит).
         */
        if (s.action == "rstack") {
            std::vector<unsigned char> seg = build_segment(pkt, d, seq, pl, 0);
            seg[d.tcp + 8]  = (unsigned char)((ack ^ 0xFFFF) >> 24);
            seg[d.tcp + 9]  = (unsigned char)((ack ^ 0xFFFF) >> 16);
            seg[d.tcp + 10] = (unsigned char)((ack ^ 0xFFFF) >> 8);
            seg[d.tcp + 11] = (unsigned char)((ack ^ 0xFFFF));
            seg[d.tcp + 13] = RB_TH_RST | RB_TH_ACK;
            send(seg, s.ttl);
            continue;
        }

        // ======================= split =======================
        if (s.action == "split") {
            size_t pos = resolve_pos(s.at, plen);
            if (pos == 0 || pos >= plen) continue;
            size_t ovl = (size_t)s.seqovl;
            if (ovl >= pos) ovl = pos > 1 ? pos - 1 : 0;

            const unsigned char *data;
            size_t dlen;
            unsigned s_seq;
            if (s.to == "end") {
                data = pl + pos;
                dlen = plen - pos;
                s_seq = seq + (unsigned)pos;
            } else {
                data = pl;
                dlen = pos;
                s_seq = (s.seq == "minus") ? seq - (unsigned)ovl : seq;
            }
            std::vector<unsigned char> seg;
            make_seg(data, dlen, s_seq, (s.to == "end") ? 0 : (int)ovl, s.pattern, seg);
            send(seg);
            continue;
        }

        // ======================= disorder =======================
        if (s.action == "disorder") {
            size_t pos = resolve_pos(s.at, plen);
            if (pos == 0 || pos >= plen) continue;
            std::vector<unsigned char> s1, s2;
            make_seg(pl + pos, plen - pos, seq + (unsigned)pos, 0, "", s1);  // хвост первым
            make_seg(pl, pos, seq, 0, "", s2);
            send(s1);
            send(s2);
            continue;
        }

        // ======================= multidisorder =======================
        /*
         * Пакет режется на несколько частей, отправляются с конца.
         * Больше сегментов — фильтру сложнее собрать поток.
         */
        if (s.action == "multidisorder") {
            int n = s.parts > 1 ? s.parts : 3;
            if (n > 8) n = 8;
            std::vector<size_t> cuts;
            for (int i = 1; i < n; i++)
                cuts.push_back((size_t)(plen * i / n));
            for (int i = (int)cuts.size() - 1; i >= 0; i--) {
                size_t from = cuts[i];
                size_t to = (i + 1 < (int)cuts.size()) ? cuts[i + 1] : plen;
                if (to <= from) continue;
                std::vector<unsigned char> seg;
                make_seg(pl + from, to - from, seq + (unsigned)from, 0, "", seg);
                send(seg);
            }
            if (!cuts.empty()) {
                std::vector<unsigned char> seg;
                make_seg(pl, cuts[0], seq, 0, "", seg);
                send(seg);
            }
            continue;
        }

        // ======================= hostfakesplit =======================
        /*
         * Подмена имени прямо внутри ClientHello: фейку подставляется
         * разрешённый домен той же длины, затем разрез.
         */
        if (s.action == "hostfakesplit") {
            std::string target = s.sni.empty() ? rt.cfg.fake_sni : s.sni;
            if (target.empty() || sni.empty()) continue;
            if (target.size() != sni.size()) {
                // длина должна совпадать, иначе структура поедет
                if (g_verbose)
                    printf("[razsplitcore] hostfakesplit: длина не совпадает (%zu vs %zu)\n",
                           target.size(), sni.size());
                continue;
            }
            std::vector<unsigned char> fake(pl, pl + plen);
            memcpy(fake.data() + sni_off, target.data(), target.size());
            size_t pos = (size_t)sni_off;
            if (pos == 0 || pos >= plen) continue;
            // фейк с подменой — малый TTL
            send(build_segment(pkt, d, seq, fake.data(), fake.size()), s.ttl);
            // настоящий разрез — без подмены
            std::vector<unsigned char> seg;
            make_seg(pl, plen, seq, 0, "", seg);
            send(seg);
            continue;
        }

        // ======================= tamper =======================
        /*
         * Правка содержимого ClientHello: меняем байт в обучающей
         * области или версию TLS. DPI видит одно, сервер — другое.
         */
        if (s.action == "tamper") {
            std::vector<unsigned char> mod(pl, pl + plen);
            if (s.tamper_mode == "tlsver" && mod.size() > 11) {
                // меняем версию записи 0x0301 -> 0x0303 наоборот
                if (mod[1] == 0x03 && mod[2] == 0x01) { mod[2] = 0x03; }
            } else if (s.tamper_mode == "random" && mod.size() > 60) {
                // правим 2 байта в random (не влияет на handshake)
                mod[11] ^= 0xFF;
                mod[12] ^= 0xFF;
            } else if (s.tamper_mode == "extlen" && mod.size() > 50) {
                // правим длину списка расширений
                for (size_t i = 43; i + 3 < mod.size(); i++) {
                    if (mod[i] == 0x03 && mod[i + 1] == 0x03) {
                        mod[i + 2] ^= 0x01;
                        break;
                    }
                }
            }
            send(build_segment(pkt, d, seq, mod.data(), mod.size()));
            continue;
        }

        // ======================= oob =======================
        if (s.action == "oob") {
            if (plen == 0) continue;
            unsigned char last = pl[plen - 1];
            std::vector<unsigned char> out = build_segment(pkt, d, seq + (unsigned)plen - 1, &last, 1);
            out[d.tcp + 13] |= RB_TH_URG;
            out[d.tcp + 18] = 0;
            out[d.tcp + 19] = 1;
            unsigned char *o = out.data();
            o[10] = o[11] = 0;
            unsigned short c = csum(o, d.ihl);
            o[10] = (unsigned char)(c >> 8); o[11] = (unsigned char)(c & 0xFF);
            o[d.tcp + 16] = o[d.tcp + 17] = 0;
            std::vector<unsigned char> pseudo(o + 12, o + 20);
            pseudo.push_back(0); pseudo.push_back(6);
            unsigned tl = (unsigned)(out.size() - d.ihl);
            pseudo.push_back((unsigned char)(tl >> 8));
            pseudo.push_back((unsigned char)(tl & 0xFF));
            pseudo.insert(pseudo.end(), out.begin() + d.ihl, out.end());
            unsigned short tc = csum(pseudo.data(), pseudo.size());
            o[d.tcp + 16] = (unsigned char)(tc >> 8); o[d.tcp + 17] = (unsigned char)(tc & 0xFF);
            send(out);
            continue;
        }

        // ======================= ipfrag / ipfrag2 =======================
        if (s.action == "ipfrag" || s.action == "ipfrag2") {
            size_t cut = (size_t)(s.pos > 0 ? s.pos : 32);
            cut = (cut / 8) * 8;
            if (cut < 8) cut = 8;
            size_t ip_cut = d.ihl + cut;
            if (ip_cut <= d.ihl || ip_cut >= d.total) continue;

            auto build_frag = [&](size_t from, size_t to, bool more) -> std::vector<unsigned char> {
                std::vector<unsigned char> f;
                f.insert(f.end(), pkt, pkt + d.ihl);
                f.insert(f.end(), pkt + from, pkt + to);
                size_t len = f.size();
                f[2] = (unsigned char)(len >> 8);
                f[3] = (unsigned char)(len & 0xFF);
                unsigned short off8 = (unsigned short)((from - d.ihl) / 8);
                unsigned short field = (unsigned short)((off8 << 3) | (more ? 0x0001 : 0));
                f[6] = (unsigned char)(field >> 8);
                f[7] = (unsigned char)(field & 0xFF);
                f[10] = f[11] = 0;
                unsigned short cc = csum(f.data(), d.ihl);
                f[10] = (unsigned char)(cc >> 8); f[11] = (unsigned char)(cc & 0xFF);
                return f;
            };

            if (s.action == "ipfrag") {
                // [начало (MF=1)] [хвост (MF=0)]
                send(build_frag(d.ihl, ip_cut, true));
                send(build_frag(ip_cut, d.total, false));
            } else {
                // ipfrag2: сначала хвост, потом начало — DPI путается в порядке
                send(build_frag(ip_cut, d.total, false));
                send(build_frag(d.ihl, ip_cut, true));
            }
            continue;
        }

        // ======================= udplen =======================
        /*
         * Для UDP: меняем длину датаграммы, добавляя хвост.
         * Применимо к QUIC.
         */
        if (s.action == "udplen") {
            // обрабатывается в QUIC-потоке, здесь нечего делать
            continue;
        }

        // ======================= hopbyhop / destopt =======================
        /*
         * Вставка IPv6-заголовка Hop-by-Hop или Destination Options.
         * Для IPv4 не применимо — пропускаем.
         */
        if (s.action == "hopbyhop" || s.action == "destopt") {
            continue;   // только IPv6, у нас IPv4-путь
        }

        // ======================= drop / send_orig =======================
        if (s.action == "drop") {
            drop_orig = true;
            continue;
        }
        if (s.action == "send_orig") {
            send(std::vector<unsigned char>(pkt, pkt + d.total));
            drop_orig = true;
            continue;
        }
    }

    (void)ttl_orig; (void)tos; (void)sent_any;
    (void)ifi; (void)subi;
    return drop_orig;
}

static void process(unsigned char *pkt, UINT len, WINDIVERT_ADDRESS *wa, Runtime &rt) {
    Pkt d = dissect(pkt, len);
    if (!d.ok) return;
    const unsigned char *pl = pkt + d.tcp + d.thl;
    size_t plen = d.total - d.tcp - d.thl;
    std::string sni;
    int sni_off = find_sni(pl, plen, sni);
    if (sni_off < 0) {
        // пакет без SNI (не ClientHello) — просто пропускаем
        WinDivertSend(g_wd, pkt, (UINT)d.total, nullptr, wa);
        return;
    }

    unsigned ip = (unsigned)((pkt[16] << 24) | (pkt[17] << 16) | (pkt[18] << 8) | pkt[19]);
    if (rt.ips_excl.match(ip)) {
        WinDivertSend(g_wd, pkt, (UINT)d.total, nullptr, wa);
        return;
    }
    if (rt.host_excl.match(sni)) {
        // домен в списке исключений — не трогаем, пропускаем как есть
        WinDivertSend(g_wd, pkt, (UINT)d.total, nullptr, wa);
        return;
    }
    const GroupRule *grp = rt.groups.find(sni);
    if (!grp && !rt.hosts.match(sni) && !rt.ips.match(ip)) {
        WinDivertSend(g_wd, pkt, (UINT)d.total, nullptr, wa);
        return;
    }

    unsigned ifi = wa->Network.IfIdx, subi = wa->Network.SubIfIdx;

    /*
     * Основной путь: стратегия из config/strategies/.
     * 1) точечная по домену (match=hosts)
     * 2) универсальная (match=all) — если точечной нет
     */
    Strategy *st = rt.strategies.find(sni);
    if (st) {
        bool drop = run_steps(*st, pkt, plen, d, pl, sni_off, sni,
                              ifi, subi, rt);
        g_count++;
        if (g_verbose || g_count <= 20)
            printf("[razsplitcore] #%llu SNI=%s стратегия=%s steps=%zu%s\n",
                   g_count, sni.c_str(), st->name.c_str(),
                   st->steps.size(), drop ? " drop" : "");
        fflush(stdout);
        if (drop) {
            // оригинал отброшен — ничего не отправляем
            return;
        }
        // стратегия не завершилась drop — пусть оригинал уйдёт как есть
        send_raw(std::vector<unsigned char>(pkt, pkt + d.total), ifi, subi, -1, rt.cfg.ipid_zero);
        return;
    }

    // параметры стратегии для этого домена (старый путь через группы)
    int e_split, e_seqovl, e_mode, e_ttl;
    bool e_fake, e_ipid0;
    std::string e_fake_sni;
    effective(rt, sni, e_split, e_seqovl, e_mode, e_fake, e_fake_sni, e_ttl, e_ipid0);

    // --- 1. фейковый ClientHello с чужим SNI ---
    if (e_fake) {
        std::vector<unsigned char> fake = cached_pattern(rt.cfg.seqovl_pattern);
        std::vector<unsigned char> fpkt;
        if (!fake.empty()) {
            fpkt.insert(fpkt.end(), pkt, pkt + d.tcp + d.thl);
            fpkt.insert(fpkt.end(), fake.begin(), fake.end());
            // подменяем имя в паттерне на fake_sni, если длина совпадает
            size_t n = e_fake_sni.size();
            const char *probe = "www.google.com";
            if (fake.size() >= 9 && n == strlen(probe)) {
                for (size_t i = 0; i + n <= fpkt.size(); i++)
                    if (memcmp(&fpkt[i], probe, n) == 0) { memcpy(&fpkt[i], e_fake_sni.data(), n); break; }
            }
            unsigned seq = ((unsigned)pkt[d.tcp + 4] << 24) | ((unsigned)pkt[d.tcp + 5] << 16) |
                           ((unsigned)pkt[d.tcp + 6] << 8) | pkt[d.tcp + 7];
            std::vector<unsigned char> seg = build_segment(pkt, d, seq, fpkt.data() + d.tcp + d.thl,
                                                           fpkt.size() - d.tcp - d.thl);
            send_raw(seg, ifi, subi, e_ttl, e_ipid0);
        }
    }

    // --- 2. настоящий ClientHello ---
    unsigned seq = ((unsigned)pkt[d.tcp + 4] << 24) | ((unsigned)pkt[d.tcp + 5] << 16) |
                   ((unsigned)pkt[d.tcp + 6] << 8) | pkt[d.tcp + 7];

    if (!rt.cfg.use_split) {
        send_raw(std::vector<unsigned char>(pkt, pkt + d.total), ifi, subi, -1, e_ipid0);
        return;
    }

    int rel = (e_split == -2) ? midsld_offset(sni) : (e_split == -1 ? 0 : e_split);
    size_t pos = (rel >= 0 && sni_off >= 0) ? (size_t)(sni_off + rel) : (size_t)(sni_off > 0 ? sni_off : 1);
    if (pos == 0 || pos >= plen) {
        send_raw(std::vector<unsigned char>(pkt, pkt + d.total), ifi, subi, -1, e_ipid0);
        return;
    }

    size_t ovl = (size_t)e_seqovl;
    // перекрытие не может быть больше позиции разреза: обрезаем, а не отключаем
    if (ovl >= pos) ovl = pos > 1 ? pos - 1 : 0;

    /*
     * РЕЖИМ MULTISPLIT — как в эталонной конфигурации.
     *
     * Отправляется ОДИН сегмент:
     *     [паттерн ovl байт] + [payload 0 .. pos)
     *     seq = seq - ovl
     *
     * Остаток payload НЕ отправляем: оригинальный пакет отбрасывается
     * (вердикт DROP), и TCP-стек клиента пришлёт недостающие данные
     * сам после подтверждения. Так DPI видит сегмент с посторонним
     * началом, а сервер собирает правильный поток.
     *
     * Проверено на эталоне: отправляется ровно один пакет
     * размером ovl + pos (при ovl=568, pos=134 -> 702 байта).
     */
    if (e_mode == 1 && ovl) {
        std::vector<unsigned char> seg1;
        seg1.resize(ovl + pos);
        fill_pattern(seg1.data(), ovl, rt.pattern);
        memcpy(seg1.data() + ovl, pl, pos);
        std::vector<unsigned char> p1 = build_segment(pkt, d, seq - (unsigned)ovl,
                                                     seg1.data(), seg1.size());
        send_raw(p1, ifi, subi, -1, e_ipid0);
        if (g_verbose || g_count <= 20)
            printf("[razsplitcore] #%llu SNI=%s %s pos=%zu ovl=%zu -> %zu байт\n",
                   g_count, sni.c_str(), (grp ? grp->name.c_str() : "default"),
                   pos, ovl, seg1.size());
        fflush(stdout);
        // оригинал НЕ дублируем: остаток досылает TCP-стек
        return;
    }

    // сегмент 1: payload[0..pos), seq = seq
    std::vector<unsigned char> p1 = build_segment(pkt, d, seq, pl, pos);
    send_raw(p1, ifi, subi, -1, e_ipid0);

    // сегмент 2: payload[pos..], seq = seq + pos
    std::vector<unsigned char> p2 = build_segment(pkt, d, seq + (unsigned)pos, pl + pos, plen - pos);
    send_raw(p2, ifi, subi, -1, e_ipid0);

    if (g_verbose || g_count <= 20)
        printf("[razsplitcore] #%llu SNI=%s pos=%zu ovl=%zu plen=%zu\n",
               g_count, sni.c_str(), pos, ovl, plen);
    fflush(stdout);
}

int main(int argc, char **argv) {
    Runtime rt;
    for (int i = 1; i < argc; i++) {
        std::string a = argv[i];
        auto nx = [&]() -> const char * { return i + 1 < argc ? argv[++i] : ""; };
        if (a == "--port") rt.cfg.port = (unsigned short)atoi(nx());
        else if (a == "--hosts") rt.cfg.hosts = nx();
        else if (a == "--hosts-exclude") rt.cfg.hosts_exclude = nx();
        else if (a == "--ipset") rt.cfg.ipset = nx();
        else if (a == "--split-pos") rt.cfg.split_pos = atoi(nx());
        else if (a == "--seqovl") rt.cfg.seqovl = atoi(nx());
        else if (a == "--mode") rt.cfg.seqovl_mode = atoi(nx());
        else if (a == "--profile") rt.cfg.profile_name = nx();
        else if (a == "--seqovl-pattern") rt.cfg.seqovl_pattern = nx();
        else if (a == "--fake-sni") strncpy_s(rt.cfg.fake_sni, nx(), 255);
        else if (a == "--fake-ttl") rt.cfg.fake_ttl = atoi(nx());
        else if (a == "--no-fake") rt.cfg.use_fake = false;
        else if (a == "--no-split") rt.cfg.use_split = false;
        else if (a == "--ip-id-zero") rt.cfg.ipid_zero = true;
        else if (a == "-v" || a == "--verbose") rt.cfg.verbose = true;
        else if (a == "-h" || a == "--help") {
            printf("razsplitcore — ядро движка RAZBLOCK\n"
                   "  --port N               порт (443)\n"
                   "  --hosts FILE           домены\n"
                   "  --hosts-exclude FILE   исключения по домену\n"
                   "  --ipset FILE           подсети\n"
                   "  --split-pos N|-2       позиция разреза (-2 = середина домена)\n"
                   "  --seqovl N             перекрытие sequence (568)\n"
                   "  --seqovl-pattern FILE  паттерн для перекрытия\n"
                   "  --fake-sni HOST        SNI фейка (www.google.com)\n"
                   "  --fake-ttl N           TTL фейка (8)\n"
                   "  --ip-id-zero           обнулять IP ID\n"
                   "  --no-fake / --no-split\n");
            return 0;
        }
    }
    g_verbose = rt.cfg.verbose;
    srand((unsigned)time(NULL));

    /*
     * Пути по умолчанию — от каталога exe. Если пользователь не указал
     * файлы явно, движок находит свои списки сам, где бы он ни лежал.
     */
    char exe_path[MAX_PATH];
    GetModuleFileNameA(nullptr, exe_path, MAX_PATH);
    std::string base(exe_path);
    size_t sl = base.find_last_of("\\/");
    if (sl != std::string::npos) base = base.substr(0, sl + 1);

    /*
     * Параметры движка берём из config\engine.json.
     * В коде нет ни TTL, ни повторов, ни списка портов — всё здесь.
     * Файл правится через интерфейс RAZBLOCK.
     */
    if (load_engine_json(rt.cfg, base + "config\\engine.json")) {
        printf("[razsplitcore] engine.json загружен: ttl=%d repeats=%d autottl=%d cutoff=%d\n",
               rt.cfg.fake_ttl, rt.cfg.fake_repeats, rt.cfg.autottl, rt.cfg.cutoff);
    } else {
        printf("[razsplitcore] engine.json не найден — работают значения по умолчанию\n");
    }

    auto pick = [&](std::string &val, const char *name) {
        if (!val.empty()) return;
        std::string cand = base + name;
        FILE *f = fopen(cand.c_str(), "rb");
        if (f) { fclose(f); val = cand; }
    };

    /*
     * Списки подключаются по маскам:
     *   lists\hosts-*.txt   — домены (кроме hosts-exclude)
     *   lists\ipset-*.txt   — подсети (кроме ipset-exclude)
     * Так можно добавлять новые файлы без правки exe.
     */
    auto load_glob = [&](const std::string &dir, const char *prefix, Domains *dom, IpRanges *ips) {
        WIN32_FIND_DATAA fd;
        HANDLE h = FindFirstFileA((dir + "\\" + prefix + "-*").c_str(), &fd);
        if (h == INVALID_HANDLE_VALUE) return 0;
        int n = 0;
        do {
            std::string name = fd.cFileName;
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
            if (name.size() < 5 || name.substr(name.size() - 4) != ".txt") continue;
            // исключения грузятся отдельной маской
            if (name.find("exclude") != std::string::npos) continue;
            std::string full = dir + "\\" + name;
            if (dom) dom->load(full.c_str());
            if (ips) ips->load(full.c_str());
            n++;
        } while (FindNextFileA(h, &fd));
        FindClose(h);
        return n;
    };

    // отдельно: файлы исключений (*-exclude.txt)
    auto load_exclude = [&](const std::string &dir, Domains *dom, IpRanges *ips) {
        WIN32_FIND_DATAA fd;
        HANDLE h = FindFirstFileA((dir + "\\*-exclude.txt").c_str(), &fd);
        if (h == INVALID_HANDLE_VALUE) return 0;
        int n = 0;
        do {
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
            std::string name = fd.cFileName;
            std::string full = dir + "\\" + name;
            if (dom && name.rfind("hosts", 0) == 0) dom->load(full.c_str());
            if (ips && name.rfind("ipset", 0) == 0) ips->load(full.c_str());
            n++;
        } while (FindNextFileA(h, &fd));
        FindClose(h);
        return n;
    };

    std::string lists_dir = base + "lists";
    std::string excl_dir = base + "lists";

    /*
     * Профиль из config\profiles.json применяется ко всем параметрам.
     * Аргументы командной строки имеют приоритет над профилем.
     */
    ProfileStore ps;
    bool prof_loaded = ps.load(base + "config\\profiles.json");
    if (prof_loaded && !rt.cfg.profile_name.empty()) ps.active = rt.cfg.profile_name;
    if (prof_loaded) {
        const ProfileValues *pv = ps.current();
        if (pv) {
            std::string sp = pv->get("split_pos", "midsld");
            if (rt.cfg.split_pos == -2) {   // не переопределено аргументом
                if (sp == "midsld") rt.cfg.split_pos = -2;
                else if (sp == "sni") rt.cfg.split_pos = -1;
                else rt.cfg.split_pos = pv->get_int("split_pos", -2);
            }
            if (rt.cfg.seqovl == 568) rt.cfg.seqovl = pv->get_int("seqovl", 568);
            rt.cfg.seqovl_mode = pv->get_int("mode", 1);
            rt.cfg.use_fake = pv->get_bool("fake", true);
            std::string fs = pv->get("fake_sni", "www.google.com");
            if (!fs.empty()) strncpy_s(rt.cfg.fake_sni, fs.c_str(), 255);
            rt.cfg.fake_ttl = pv->get_int("fake_ttl", 8);
            rt.cfg.ipid_zero = pv->get_bool("ip_id_zero", false);
            std::string pat = pv->get("pattern", "patterns/tls_google.bin");
            if (!pat.empty()) {
                for (auto &c : pat) if (c == '/') c = '\\';
                rt.cfg.seqovl_pattern = base + pat;
            }
            printf("[razsplitcore] профиль: %s (%s)\n", ps.active.c_str(),
                   pv->get("description", "").c_str());
        } else {
            printf("[razsplitcore] профиль '%s' не найден в profiles.json\n", ps.active.c_str());
        }
    }

    if (rt.cfg.hosts.empty() && rt.cfg.ipset.empty()) {
        int nh = load_glob(lists_dir, "hosts", &rt.hosts, nullptr);
        int ni = load_glob(lists_dir, "ipset", nullptr, &rt.ips);
        load_exclude(excl_dir, &rt.host_excl, &rt.ips_excl);
        rt.pattern = load_pattern((base + "patterns\\tls_google.bin").c_str());
        printf("[razsplitcore] загружено файлов: домены=%d подсети=%d, база=%s\n", nh, ni, base.c_str());
    } else {
        pick(rt.cfg.hosts, "lists\\hosts-all.txt");
        pick(rt.cfg.hosts_exclude, "lists\\hosts-exclude.txt");
        pick(rt.cfg.ipset, "lists\\ipset-all.txt");
        pick(rt.cfg.seqovl_pattern, "patterns\\tls_google.bin");
        if (!rt.cfg.hosts.empty()) rt.hosts.load(rt.cfg.hosts.c_str());
        if (!rt.cfg.hosts_exclude.empty()) rt.host_excl.load(rt.cfg.hosts_exclude.c_str());
        if (!rt.cfg.ipset.empty()) rt.ips.load(rt.cfg.ipset.c_str());
        rt.pattern = load_pattern(rt.cfg.seqovl_pattern);
        rt.quic_template = load_pattern(rt.cfg.quic_template.empty() ? (base + "patterns\\quic_google.bin").c_str() : rt.cfg.quic_template.c_str());
    }
    /*
     * Шаблон QUIC нужен и в обычном режиме (без явных путей):
     * он используется для фейков голоса Discord и QUIC.
     */
    if (rt.quic_template.empty()) {
        rt.quic_template = load_pattern(base + "patterns\\quic_google.bin");
    }
    rt.ips_excl.add("0.0.0.0/8"); rt.ips_excl.add("10.0.0.0/8");
    rt.ips_excl.add("100.64.0.0/10"); rt.ips_excl.add("127.0.0.0/8");
    rt.ips_excl.add("169.254.0.0/16"); rt.ips_excl.add("172.16.0.0/12");
    rt.ips_excl.add("192.168.0.0/16"); rt.ips_excl.add("224.0.0.0/4");
    // паттерн уже загружен выше (или взят из --seqovl-pattern)

    /*
     * Правила по группам: позволяют применять РАЗНЫЕ стратегии
     * к разным частям одного сервиса (страница YouTube и его видео
     * требуют разного).
    /*
     * Стратегии из ПАПКИ config/strategies/ — каждая в своём файле.
     * Добавил .json файл -> стратегия появилась. Перезапуск не нужен.
     */
    {
        int nfiles = rt.strategies.load_dir(base + "config\\strategies",
                                            base + "lists");
        if (nfiles > 0) {
            printf("[razsplitcore] стратегий: %d -> %s\n", nfiles,
                   rt.strategies.summary().c_str());
            if (!rt.strategies.universal.empty())
                printf("[razsplitcore] универсальная: %s (обрабатывает всё)\n",
                       rt.strategies.universal.front()->name.c_str());
        } else {
            printf("[razsplitcore] папка config\\strategies пуста или не найдена\n");
        }
    }


    /*
     * Фильтр исключает служебный трафик на уровне ядра: пакеты к этим
     * адресам WinDivert даже не отдаёт движку. Иначе работа движка
     * рвёт соединение с панелью управления.
     *
     * Список адресов берётся из config\exclude-ip.txt (по одной строке).
     * Так можно добавить сколько угодно адресов без пересборки exe.
     */
    std::string excl_ips;
    {
        std::string ef = base + "config\\exclude-ip.txt";
        FILE *f = fopen(ef.c_str(), "r");
        if (f) {
            char line[128];
            while (fgets(line, sizeof(line), f)) {
                std::string s(line);
                size_t h = s.find('#');
                if (h != std::string::npos) s = s.substr(0, h);
                size_t b = s.find_first_not_of(" \t\r\n");
                if (b == std::string::npos) continue;
                s = s.substr(b);
                while (!s.empty() && isspace((unsigned char)s.back())) s.pop_back();
                if (s.empty() || s.find('/') != std::string::npos) continue;
                excl_ips += " and ip.DstAddr != " + s;
            }
            fclose(f);
        }
    }
    if (excl_ips.empty()) excl_ips = " and ip.DstAddr != 3.173.21.63";

    char filter[1024];
    snprintf(filter, sizeof(filter),
             "outbound and tcp and tcp.DstPort == %u and ip%s", rt.cfg.port, excl_ips.c_str());
    g_wd = WinDivertOpen(filter, WINDIVERT_LAYER_NETWORK, 0, 0);
    if (g_wd == INVALID_HANDLE_VALUE) {
        fprintf(stderr, "WinDivertOpen failed: %lu\n", GetLastError());
        return 1;
    }
    printf("[razsplitcore] исключено адресов: %d\n", (int)(excl_ips.size() / 22));

    /*
     * Отдельные хендлы для UDP:
     *   1) QUIC (UDP/443) — интернет-трафик браузеров
     *   2) голос Discord (19294-19344, 50000-50100) — голосовые каналы
     * Каждый профиль открывается независимо: если один не удался,
     * остальные работают.
     */
    HANDLE g_wd_udp = INVALID_HANDLE_VALUE;
    if (rt.cfg.enable_quic) {
        char ufilter[1024];
        snprintf(ufilter, sizeof(ufilter),
                 "udp and udp.DstPort == 443 and ip%s", excl_ips.c_str());
        g_wd_udp = WinDivertOpen(ufilter, WINDIVERT_LAYER_NETWORK, 0, 0);
        if (g_wd_udp != INVALID_HANDLE_VALUE) {
            printf("[razsplitcore] QUIC (UDP/443) включён\n");
        } else {
            printf("[razsplitcore] QUIC: не удалось открыть фильтр (%lu)\n", GetLastError());
        }
    }

    HANDLE g_wd_voice = INVALID_HANDLE_VALUE;
    if (rt.cfg.enable_voice) {
        /*
         * Голосовой UDP. Порты и сети берутся из config\engine.json —
         * в коде их нет. Меняется через вкладку «Настройки» в RAZBLOCK.
         */
        std::string f = "udp and (";
        bool first = true;
        for (const PortRange &pr : rt.cfg.voice_ports) {
            if (!first) f += " or ";
            first = false;
            f += "udp.DstPort >= " + std::to_string(pr.from) +
                 " and udp.DstPort <= " + std::to_string(pr.to);
        }
        for (const NetRange &nr : rt.cfg.voice_nets) {
            if (!first) f += " or ";
            first = false;
            unsigned lo = nr.net;
            unsigned mask = (nr.bits <= 0) ? 0u : (0xFFFFFFFFu << (32 - nr.bits));
            unsigned hi = lo | (~mask & 0xFFFFFFFFu);
            char buf[128];
            snprintf(buf, sizeof(buf),
                     "(ip.DstAddr >= %u.%u.%u.%u and ip.DstAddr <= %u.%u.%u.%u)",
                     (lo >> 24) & 0xFF, (lo >> 16) & 0xFF, (lo >> 8) & 0xFF, lo & 0xFF,
                     (hi >> 24) & 0xFF, (hi >> 16) & 0xFF, (hi >> 8) & 0xFF, hi & 0xFF);
            f += buf;
        }
        if (first) f += "udp.DstPort != 0";   // нет ни портов, ни сетей
        f += ")";
        // исключаем служебные порты (NTP, DNS)
        for (int ep : rt.cfg.exclude_ports) {
            f += " and udp.DstPort != " + std::to_string(ep);
        }
        f += " and ip";
        f += excl_ips;

        g_wd_voice = WinDivertOpen(f.c_str(), WINDIVERT_LAYER_NETWORK, 0, 0);
        if (g_wd_voice != INVALID_HANDLE_VALUE) {
            printf("[razsplitcore] голосовой UDP включён: порты %s\n",
                   rt.cfg.voice_ports_text.c_str());
        } else {
            printf("[razsplitcore] голос: фильтр не открылся (%lu)\n", GetLastError());
        }
    }
    if (!rt.quic_template.empty()) {
        printf("[razsplitcore] шаблон QUIC: %zu байт\n", rt.quic_template.size());
    }

    printf("[razsplitcore] фильтр: %s\n", filter);
    printf("[razsplitcore] домены=%zu исключения=%zu подсети=%zu паттерн=%zu байт\n",
           rt.hosts.suffix.size() + rt.hosts.exact.size(),
           rt.host_excl.suffix.size() + rt.host_excl.exact.size(),
           rt.ips.v.size(), rt.pattern.size());
    if (rt.hosts.suffix.empty() && rt.ips.v.empty()) {
        fprintf(stderr, "[razsplitcore] ВНИМАНИЕ: списки пусты, обход работать не будет.\n"
                        "[razsplitcore] Проверьте файлы в каталоге: %s\n", base.c_str());
    }
    printf("[razsplitcore] split=%d seqovl=%d fake=%d ttl=%d ipid0=%d mode=%d\n",
           rt.cfg.split_pos, rt.cfg.seqovl, (int)rt.cfg.use_fake,
           rt.cfg.fake_ttl, (int)rt.cfg.ipid_zero, rt.cfg.seqovl_mode);
    fflush(stdout);

    time_t last_strategy_check = 0;
    long long last_strategy_mtime = 0;
std::vector<unsigned char> buf(65536);
    WINDIVERT_ADDRESS wa;
    UINT rl = 0;

    /*
     * Поток для QUIC: отдельный хендл и отдельный цикл.
     * TCP и UDP нельзя читать из одного хендла, поэтому два потока.
     */
    std::thread quic_thread;

    if (g_wd_udp != INVALID_HANDLE_VALUE) {
        quic_thread = std::thread([&rt, g_wd_udp]() {
            std::vector<unsigned char> ubuf(65536);
            WINDIVERT_ADDRESS uwa;
            UINT url = 0;
            while (true) {
                memset(&uwa, 0, sizeof(uwa));
                if (!WinDivertRecv(g_wd_udp, ubuf.data(), (UINT)ubuf.size(), &url, &uwa)) {
                    DWORD e = GetLastError();
                    if (e == ERROR_NO_DATA) continue;
                    Sleep(1);
                    continue;
                }
                const uint8_t *u = ubuf.data();
                size_t ulen = url;

                // IPv4 + UDP
                size_t ihl = (u[0] & 0x0F) * 4;
                if (ulen < ihl + 8 + 1200 || ihl < 20 || (u[0] >> 4) != 4) {
                    WinDivertSend(g_wd_udp, ubuf.data(), url, nullptr, &uwa);
                    continue;
                }
                size_t pay_off = ihl + 8;
                const uint8_t *up = u + pay_off;
                size_t uplen = ulen - pay_off;

                if (!is_quic_initial(up, uplen)) {
                    WinDivertSend(g_wd_udp, ubuf.data(), url, nullptr, &uwa);
                    continue;
                }

                /*
                 * SNI в QUIC Initial зашифрован, поэтому решение принимаем
                 * по адресу назначения. Списки доменов тут не помогут —
                 * только подсети из ipset (и их исключения).
                 */
                std::string sni = quic_find_sni(up, uplen);
                unsigned ip = (unsigned)((u[16] << 24) | (u[17] << 16) | (u[18] << 8) | u[19]);
                if (rt.ips_excl.match(ip)) {
                    WinDivertSend(g_wd_udp, ubuf.data(), url, nullptr, &uwa);
                    continue;
                }
                bool in_list = rt.ips.match(ip);
                if (!in_list && !sni.empty()) {
                    if (rt.host_excl.match(sni)) {
                        WinDivertSend(g_wd_udp, ubuf.data(), url, nullptr, &uwa);
                        continue;
                    }
                    in_list = rt.groups.find(sni) != nullptr || rt.hosts.match(sni);
                }
                if (!in_list) {
                    WinDivertSend(g_wd_udp, ubuf.data(), url, nullptr, &uwa);
                    continue;
                }

                // --- фейковый QUIC Initial с чужим SNI ---
                if (!rt.quic_template.empty()) {
                    std::vector<unsigned char> fake_pkt(u, u + pay_off);
                    std::vector<unsigned char> fq = rt.quic_template;
                    // подменяем SNI в шаблоне на разрешённый
                    std::string fsn = rt.cfg.fake_sni;
                    if (!fsn.empty()) quic_replace_sni(fq, fsn);
                    fake_pkt.insert(fake_pkt.end(), fq.begin(), fq.end());

                    // правим длины UDP и IP
                    size_t udp_len = fake_pkt.size() - ihl;
                    fake_pkt[ihl + 4] = (unsigned char)(udp_len >> 8);
                    fake_pkt[ihl + 5] = (unsigned char)(udp_len & 0xFF);
                    fake_pkt[2] = (unsigned char)(fake_pkt.size() >> 8);
                    fake_pkt[3] = (unsigned char)(fake_pkt.size() & 0xFF);
                    // малый TTL — до сервера фейк не дойдёт
                    fake_pkt[8] = 3;
                    // пересчитываем суммы
                    fake_pkt[10] = fake_pkt[11] = 0;
                    unsigned short ipc = csum(fake_pkt.data(), ihl);
                    fake_pkt[10] = (unsigned char)(ipc >> 8);
                    fake_pkt[11] = (unsigned char)(ipc & 0xFF);
                    fake_pkt[ihl + 6] = fake_pkt[ihl + 7] = 0;

                    WINDIVERT_ADDRESS fwa;
                    memset(&fwa, 0, sizeof(fwa));
                    fwa.Outbound = 1;
                    fwa.IPChecksum = 1;
                    fwa.UDPChecksum = 1;
                    fwa.Network.IfIdx = uwa.Network.IfIdx;
                    fwa.Network.SubIfIdx = uwa.Network.SubIfIdx;
                    WINDIVERT_ADDRESS addr2 = fwa;
                    WinDivertSend(g_wd_udp, fake_pkt.data(), (UINT)fake_pkt.size(),
                                  nullptr, &addr2);
                }

                // настоящий пакет уходит как есть
                WinDivertSend(g_wd_udp, ubuf.data(), url, nullptr, &uwa);
                if (g_verbose)
                    printf("[razsplitcore] QUIC SNI=%s ip=%u.%u.%u.%u\n",
                           sni.c_str(), u[16], u[17], u[18], u[19]);
            }
        });
        quic_thread.detach();
    }

    while (true) {
        /*
         * Голосовой поток: фейковый UDP-пакет с малым TTL перед настоящим.
         * DPI видит «правильный» пакет, сервер фейк отбрасывает по TTL.
         */
        if (g_wd_voice != INVALID_HANDLE_VALUE) {
            // запуск отдельного потока на голос
            static bool voice_started = false;
            if (!voice_started) {
                voice_started = true;
                std::thread([&rt, g_wd_voice]() {
                    HANDLE h = g_wd_voice;
                    std::vector<unsigned char> vb(65536);
                    WINDIVERT_ADDRESS va;
                    UINT vl = 0;
                    std::vector<unsigned char> fake = rt.quic_template;
                    int repeats = rt.cfg.udp_repeats > 0 ? rt.cfg.udp_repeats : 6;
                    /*
                     * Cutoff: фейки нужны только чтобы «сбить» DPI на старте
                     * соединения. Если слать их на каждый пакет — канал
                     * забивается, и DPI отвечает RST (в логе игры это
                     * NetworkReset). Эталонная конфигурация шлёт фейки
                     * только на первые 2 пакета каждого соединения.
                     */
                    std::map<unsigned, int> sent_per_host;
                    std::map<unsigned, unsigned char> incoming_ttl;
                    /*
                     * Cutoff: сколько первых пакетов к каждому серверу
                     * получают фейки. 0 = БЕЗ ограничения (фейки на все).
                     */
                    int cutoff = rt.cfg.udp_cutoff > 0 ? rt.cfg.udp_cutoff : 0;
                    while (true) {
                        memset(&va, 0, sizeof(va));
                        if (!WinDivertRecv(h, vb.data(), (UINT)vb.size(), &vl, &va)) {
                            DWORD e = GetLastError();
                            if (e == ERROR_NO_DATA) continue;
                            Sleep(1);
                            continue;
                        }
                        size_t ihl = (vb[0] & 0x0F) * 4;
                        if (vl < ihl + 8 || ihl < 20 || (vb[0] >> 4) != 4) {
                            WinDivertSend(h, vb.data(), vl, nullptr, &va);
                            continue;
                        }
                        unsigned ip = (unsigned)((vb[16] << 24) | (vb[17] << 16) |
                                                 (vb[18] << 8) | vb[19]);
                        // локальные сети не трогаем (в WinDivert нет оператора NOT)
                        unsigned a1 = vb[16], a2 = vb[17];
                        bool local = (a1 == 10) || (a1 == 127) ||
                                     (a1 == 192 && a2 == 168) ||
                                     (a1 == 172 && a2 >= 16 && a2 <= 31) ||
                                     (a1 == 169 && a2 == 254);
                        if (local || rt.ips_excl.match(ip) || fake.empty()) {
                            WinDivertSend(h, vb.data(), vl, nullptr, &va);
                            continue;
                        }
                        /*
                         * Фейки отправляем ТОЛЬКО на исходящие пакеты.
                         * Иначе на каждый входящий ответ мы льём 6 фейков —
                         * это засоряет канал и DPI отвечает RST.
                         * Входящие просто пропускаем.
                         */
                        /*
                         * Определение направления.
                         *
                         * ВАЖНО: WinDivert на этой системе помечает ВСЕ UDP-пакеты
                         * как Outbound=0 — и уходящие, и приходящие. Поле
                         * va.Outbound для UDP недостоверно, поэтому направление
                         * определяем по адресу: пакет ИСХОДЯЩИЙ, если он уходит
                         * на шлюз (не из локальной сети к нам).
                         *
                         * Признак: адрес отправителя ЛОКАЛЬНЫЙ — тогда пакет
                         * уходит от нас (outbound). Если отправитель внешний —
                         * пакет пришёл к нам (inbound).
                         */
                        unsigned sa1 = vb[12], sa2 = vb[13];
                        bool src_local = (sa1 == 10) || (sa1 == 127) ||
                                         (sa1 == 192 && sa2 == 168) ||
                                         (sa1 == 172 && sa2 >= 16 && sa2 <= 31) ||
                                         (sa1 == 169 && sa2 == 254);
                        bool outbound = va.Outbound != 0 || src_local;
                        if (!outbound) {
                            /*
                             * ВХОДЯЩИЙ пакет: запоминаем его TTL.
                             * По нему вычисляется сколько хопов до DPI —
                             * как в эталонном движке (autottl_discover -> hop_count_guess).
                             */
                            unsigned char ittl = vb[8];
                            unsigned short idport = (unsigned short)((vb[ihl + 2] << 8) | vb[ihl + 3]);
                            unsigned ikey = ip ^ ((unsigned)idport << 16);
                            if (!incoming_ttl.count(ikey))
                                incoming_ttl[ikey] = ittl;
                            WinDivertSend(h, vb.data(), vl, nullptr, &va);
                            continue;
                        }
                        /*
                         * Cutoff: на каждое направление (IP:порт)
                         * шлём фейки только первые N пакетов.
                         */
                        unsigned short dport = (unsigned short)((vb[ihl + 2] << 8) | vb[ihl + 3]);
                        unsigned key = ip ^ ((unsigned)dport << 16);
                        int sent = sent_per_host[key];

                        /*
                         * Пропускаем служебный трафик.
                         *
                         * STUN — только установка соединения, фейки на него
                         * бесполезны: соединение уже установлено. Заодно
                         * отсекает мусор из «голосового» диапазона портов.
                         */
                        {
                            size_t pl_off = ihl + 8;
                            size_t pl_len = vl > pl_off ? vl - pl_off : 0;
                            if (is_stun_payload(vb.data() + pl_off, pl_len)) {
                                WinDivertSend(h, vb.data(), vl, nullptr, &va);
                                continue;
                            }
                        }

                        // cutoff == 0 -> без ограничения, фейки на каждый пакет

                        if (cutoff > 0 && sent >= cutoff) {

                            WinDivertSend(h, vb.data(), vl, nullptr, &va);

                            continue;

                        }

                        sent_per_host[key] = sent + 1;

                        // фейки с малым TTL
                        std::vector<unsigned char> head(vb.data(), vb.data() + ihl + 8);
                        std::vector<unsigned char> fk(head);
                        fk.insert(fk.end(), fake.begin(), fake.end());
                        size_t ulen = fk.size() - ihl;
                        fk[ihl + 4] = (unsigned char)(ulen >> 8);
                        fk[ihl + 5] = (unsigned char)(ulen & 0xFF);
                        fk[2] = (unsigned char)(fk.size() >> 8);
                        fk[3] = (unsigned char)(fk.size() & 0xFF);
                        /*
                         * AutoTTL: TTL фейка = TTL настоящего пакета минус 2.
                         * Так фейк умирает ровно перед DPI, а не раньше
                         * и не позже. Фиксированный TTL=8 работал хуже:
                         * при TTL пакета 64 он умирал слишком рано.
                         */
                        /*
                         * AutoTTL — та же формула, что в эталонном движке:
                         *
                         *   hop_count_guess(ttl_ответа):
                         *       ttl > 223       -> 255 - ttl
                         *       ttl 97..127     -> 128 - ttl
                         *       ttl 33..63      -> 64 - ttl
                         *   autottl_eval(hop, delta):
                         *       fake = lim(hop + delta, min, max)
                         *
                         * Hop берём из TTL ВХОДЯЩИХ пакетов этого сервера:
                         * он показывает, сколько хопов до DPI/сервера.
                         * Если ответов ещё не было — используем фиксированный TTL.
                         */
                        unsigned char fttl;
                        {
                            unsigned ikey2 = ip ^ ((unsigned)dport << 16);
                            auto itq = incoming_ttl.find(ikey2);
                            unsigned char hop = 0;
                            if (itq != incoming_ttl.end()) {
                                unsigned char t = itq->second;
                                if (t > 223)      hop = (unsigned char)(255 - t);
                                else if (t > 96 && t < 128) hop = (unsigned char)(128 - t);
                                else if (t > 32 && t < 64)  hop = (unsigned char)(64 - t);
                            }
                            if (hop) {
                                int d = (int)hop + rt.cfg.udp_autottl;
                                if (d < 1) d = 1;
                                if (d > 255) d = 255;
                                fttl = (unsigned char)d;
                            } else {
                                fttl = (unsigned char)(rt.cfg.fake_ttl > 0 ? rt.cfg.fake_ttl : 8);
                            }
                        }
                        fk[10] = fk[11] = 0;
                        unsigned short ic = csum(fk.data(), ihl);
                        fk[10] = (unsigned char)(ic >> 8);
                        fk[11] = (unsigned char)(ic & 0xFF);
                        fk[ihl + 6] = fk[ihl + 7] = 0;
                        for (int r = 0; r < repeats; r++) {
                            WINDIVERT_ADDRESS fa;
                            memset(&fa, 0, sizeof(fa));
                            fa.Outbound = 1;
                            fa.IPChecksum = 1;
                            fa.UDPChecksum = 1;
                            fa.Network.IfIdx = va.Network.IfIdx;
                            fa.Network.SubIfIdx = va.Network.SubIfIdx;
                            WinDivertSend(h, fk.data(), (UINT)fk.size(), nullptr, &fa);
                        }
                        WinDivertSend(h, vb.data(), vl, nullptr, &va);
                        if (g_verbose) {
                            size_t pl_off2 = ihl + 8;
                            size_t pl_len2 = vl > pl_off2 ? vl - pl_off2 : 0;
                            printf("[razsplitcore] медиа: ip=%u.%u.%u.%u:%u размер=%zu повторов=%d\n",
                                   vb[16], vb[17], vb[18], vb[19], dport, pl_len2, repeats);
                        }
                    }
                }).detach();
            }
        }

        /*
         * Горячая перезагрузка стратегий.
         * Раз в секунду сравниваем время изменения ПАПКИ config/strategies.
         * Добавил, изменил или удалил файл стратегии — движок перечитает
         * папку без перезапуска.
         */
        if (time(NULL) != last_strategy_check) {
            last_strategy_check = time(NULL);
            WIN32_FIND_DATAA fd;
            HANDLE hf = FindFirstFileA((base + "config\\strategies\\*").c_str(), &fd);
            FILETIME newest = {0, 0};
            if (hf != INVALID_HANDLE_VALUE) {
                do {
                    if (CompareFileTime(&fd.ftLastWriteTime, &newest) > 0)
                        newest = fd.ftLastWriteTime;
                } while (FindNextFileA(hf, &fd));
                FindClose(hf);
            }
            long long stamp = ((long long)newest.dwHighDateTime << 32) |
                              (long long)newest.dwLowDateTime;
            if (stamp && stamp != last_strategy_mtime) {
                last_strategy_mtime = stamp;
                int nfiles = rt.strategies.load_dir(base + "config\\strategies",
                                                    base + "lists");
                if (nfiles > 0) {
                    printf("[razsplitcore] стратегии перезагружены: %d файлов\n", nfiles);
                    fflush(stdout);
                }
            }
        }

        memset(&wa, 0, sizeof(wa));
        if (!WinDivertRecv(g_wd, buf.data(), (UINT)buf.size(), &rl, &wa)) {
            DWORD e = GetLastError();
            if (e == ERROR_NO_DATA) continue;
            Sleep(1);
            continue;
        }
        Pkt d = dissect(buf.data(), rl);

        /*
         * Перенаправление адреса: делается ДО разбора SNI,
         * потому что после подмены домен остаётся прежним.
         * Перенаправленный пакет отправляется как есть — без
         * фейков и разреза (сервер в другой сети).
         */
        if (d.ok && apply_redirect(buf.data(), d.total, rt, g_verbose)) {
            /*
             * Отправляем с пересчётом контрольных сумм (адрес изменён)
             * и с явными индексами интерфейса — как в send_raw.
             * Без этого пакет не уходит в сеть.
             */
            WINDIVERT_ADDRESS rwa;
            memset(&rwa, 0, sizeof(rwa));
            rwa.Outbound = 1;
            rwa.IPChecksum = 1;
            rwa.TCPChecksum = 1;
            rwa.UDPChecksum = 1;
            rwa.Network.IfIdx = wa.Network.IfIdx;
            rwa.Network.SubIfIdx = wa.Network.SubIfIdx;
            if (WinDivertSend(g_wd, buf.data(), (UINT)d.total, nullptr, &rwa) == 0) {
                if (g_verbose) {
                    DWORD e = GetLastError();
                    if (e != ERROR_HOST_UNREACHABLE)
                        printf("[razsplitcore] redirect send failed: %lu\n", e);
                }
            }
            continue;
        }

        bool ours = false;
        if (d.ok) {
            std::string sni;
            ours = find_sni(buf.data() + d.tcp + d.thl, d.total - d.tcp - d.thl, sni) >= 0;
        }
        if (ours) {
            g_count++;
            process(buf.data(), rl, &wa, rt);
        } else {
            WinDivertSend(g_wd, buf.data(), rl, nullptr, &wa);
        }
    }
    WinDivertClose(g_wd);
    return 0;
}












































