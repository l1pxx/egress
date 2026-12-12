/*
 * egrquic.h — обработка UDP/443 (QUIC).
 *
 * Зачем отдельный модуль:
 *   TCP и UDP блокируются по-разному. YouTube умеет отдавать видео
 *   по QUIC (UDP/443), и если этот канал открыть — видео может пойти
 *   в обход блокировки TCP-диапазона.
 *
 * Приём: перед настоящим QUIC Initial отправляем фейковый QUIC Initial
 * с чужим SNI (обычно www.google.com) и малым TTL. DPI видит «разрешённый»
 * хендшейк, а до сервера фейк не доходит.
 *
 * Формат QUIC (RFC 9000):
 *   заголовок: 0xc0 | version(4) | DCIDLen | DCID | SCIDLen | SCID | token
 *   SNI лежит внутри CRYPTO-фрейма в client hello, как в TLS.
 */
#pragma once
#include <cstdint>
#include <cstring>
#include <vector>
#include <string>

// признаки QUIC Initial (длинный заголовок, версия 1 или 2)
static inline bool is_quic_initial(const uint8_t *p, size_t len) {
    if (len < 1200) return false;             // QUIC Initial минимум 1200 байт
    if (!(p[0] & 0x80)) return false;         // long header
    unsigned ver = (p[1] << 24) | (p[2] << 16) | (p[3] << 8) | p[4];
    if (ver == 0) return false;               // version negotiation
    if (ver != 0x00000001 && ver != 0x6b3343cf) return false;  // v1, v2
    return true;
}

/*
 * Подменяет SNI внутри QUIC Initial на заданный.
 * Это возможно, потому что начальный client hello QUIC не зашифрован
 * (шифрование начинается позже, после ключей).
 *
 * Возвращает true, если нашли и заменили.
 */
static inline bool quic_replace_sni(std::vector<uint8_t> &pkt,
                                    const std::string &new_sni) {
    // ищем строку "www.google.com" или любой домен внутри пакета
    // (в QUIC Initial client hello SNI лежит открытым текстом)
    const char *probe = "www.google.com";
    size_t plen = strlen(probe);
    if (new_sni.size() != plen) return false;

    for (size_t i = 0; i + plen <= pkt.size(); i++) {
        if (memcmp(&pkt[i], probe, plen) == 0) {
            memcpy(&pkt[i], new_sni.data(), plen);
            return true;
        }
    }
    return false;
}

/*
 * Достаёт SNI из QUIC Initial, если он там открытым текстом.
 * Ищем последовательность вида: <len16><len8><domain>
 */
static inline std::string quic_find_sni(const uint8_t *p, size_t len) {
    for (size_t i = 0; i + 5 < len; i++) {
        // длина имени (1 байт) + печатные символы + точка
        size_t nl = p[i];
        if (nl < 4 || nl > 200) continue;
        if (i + 1 + nl > len) continue;
        const uint8_t *name = p + i + 1;
        bool okn = true;
        int dots = 0;
        for (size_t k = 0; k < nl; k++) {
            uint8_t c = name[k];
            if (c == '.') { dots++; continue; }
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_')) {
                okn = false;
                break;
            }
        }
        if (okn && dots >= 1) {
            return std::string((const char *)name, nl);
        }
    }
    return "";
}

/*
 * Собирает фейковый QUIC Initial: берёт готовый шаблон и при необходимости
 * подменяет в нём SNI.
 */
static inline std::vector<uint8_t> quic_build_fake(const std::vector<uint8_t> &tmpl,
                                                   const std::string &fake_sni) {
    std::vector<uint8_t> out = tmpl;
    if (!fake_sni.empty()) {
        quic_replace_sni(out, fake_sni);
    }
    return out;
}
