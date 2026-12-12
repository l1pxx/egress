/*
 * egractions.h — все приёмы десинхронизации.
 *
 * Каждый приём — функция над пакетом. Интерпретатор стратегий
 * (egrstrategy.h) вызывает их по имени из JSON.
 *
 * Полный набор, как в zapret:
 *
 *   Фейки:
 *     fake          — ClientHello с чужим SNI (копия или шаблон)
 *     fakedsplit    — фейковый сегмент + настоящий разрез
 *     fakeknown     — фейк по типу протокола
 *     syndata       — данные внутри SYN
 *     synack        — фейковый SYN-ACK (сбрасывает состояние DPI)
 *     rstack        — RST с неверным ACK (DPI закрывает поток)
 *
 *   Разрезы:
 *     split         — разрез с перекрытием seq
 *     disorder      — сегменты в обратном порядке
 *     multidisorder — много сегментов, разброс
 *     hostfakesplit — подмена имени внутри ClientHello
 *
 *   Правки содержимого:
 *     tamper        — изменить байты (версия TLS, длина)
 *     oob           — байт с флагом URG
 *
 *   Сетевые:
 *     ipfrag        — фрагментация IP (2 части)
 *     ipfrag2       — фрагментация IP (последняя часть отдельно)
 *     ipid          — IP identification
 *     hopbyhop      — вставка IPv6 Hop-by-Hop (маскировка)
 *     udplen        — изменение длины UDP
 *
 *   Управление:
 *     drop / send_orig
 *
 * ВАЖНО: приёмы с префиксом «фейк» отправляют пакет с малым TTL,
 * поэтому до сервера он не доходит, а DPI его видит.
 */
#pragma once
#include <cstdint>
#include <vector>
#include <string>
#include <cstring>

// флаги TCP
#define RB_TH_FIN 0x01
#define RB_TH_SYN 0x02
#define RB_TH_RST 0x04
#define RB_TH_PSH 0x08
#define RB_TH_ACK 0x10
#define RB_TH_URG 0x20

struct ActionCtx {
    const uint8_t *pkt;       // весь IP-пакет
    size_t pkt_len;
    size_t ihl;               // длина IP-заголовка
    size_t tcp_off;           // смещение TCP
    size_t thl;               // длина TCP-заголовка с опциями
    const uint8_t *payload;   // полезная нагрузка TCP
    size_t payload_len;
    uint32_t seq;
    uint32_t ack;
    uint16_t flags;
    uint16_t win;
    uint8_t ttl;
    uint8_t tos;
    uint16_t ipid;
    unsigned ifidx;
    unsigned subifidx;
    std::string sni;
    int sni_off;
};

// проверка: поддерживает ли движок такое действие
static inline bool action_supported(const std::string &a) {
    static const char *known[] = {
        "fake", "fakedsplit", "fakeknown", "syndata", "synack", "rstack",
        "split", "disorder", "multidisorder", "hostfakesplit",
        "tamper", "oob", "ipfrag", "ipfrag2", "ipid",
        "hopbyhop", "destopt", "udplen",
        "drop", "send_orig"
    };
    for (const char *k : known) if (a == k) return true;
    return false;
}
