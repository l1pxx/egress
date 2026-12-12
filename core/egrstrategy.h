/*
 * egrstrategy.h — стратегии как данные.
 *
 * КАЖДАЯ СТРАТЕГИЯ — ОТДЕЛЬНЫЙ ФАЙЛ в папке config/strategies/.
 * Чтобы добавить стратегию: создай один .json файл. Перезапуск не нужен —
 * движок перечитывает папку на лету.
 *
 * Формат файла (пример config/strategies/youtube-4k.json):
 *
 *   {
 *     "name": "youtube-4k",
 *     "description": "YouTube: страницы и видео 4K",
 *     "match": "hosts",                       // hosts | all | ipset
 *     "items": "hosts-youtube.txt",           // файл списка доменов из lists/
 *     "enabled": true,
 *     "priority": 100,                        // больше = проверяется раньше
 *     "steps": [
 *       { "action": "ipid", "mode": "zero" },
 *       { "action": "split", "at": "midsld", "to": "pos", "seq": "minus",
 *         "seqovl": 568, "pattern": "patterns/tls_google.bin" },
 *       { "action": "drop" }
 *     ]
 *   }
 *
 * Поле match:
 *   "hosts" — только домены из items (точечная стратегия)
 *   "all"   — ВСЕ домены и подсети (универсальная, максимальный охват)
 *
 * Сдерживание: стратегии проверяются по убыванию priority.
 * Если домен подошёл двум — сработает та, у которой priority больше.
 */
#pragma once
#include <string>
#include <vector>
#include <fstream>
#include <sstream>
#include <cstdio>
#include <cstring>

struct Step {
    std::string action;      // fake | split | disorder | multidisorder |
                             // fakedsplit | hostfakesplit | tamper | oob |
                             // ipfrag | ipfrag2 | rstack | synack | syndata |
                             // ipid | drop | send_orig
    bool enabled = true;
    // fake
    std::string sni;
    int ttl = 8;
    std::string from = "pattern";
    bool fooling_ts = false;   // портить TCP timestamp
    // split
    std::string at = "midsld";
    std::string to = "pos";
    std::string seq = "orig";
    int seqovl = 0;
    std::string pattern;
    // ipid
    std::string mode = "zero";
    // multidisorder
    int parts = 3;
    // tamper
    std::string tamper_mode;
    // oob
    int byte = -1;
    // ipfrag
    int pos = 32;
};

struct Strategy {
    std::string name;
    std::string description;
    std::string match = "hosts";      // hosts | all
    std::string items;                // файл списка доменов
    bool enabled = true;
    int priority = 100;
    std::string file;                 // откуда загружена
    std::vector<Step> steps;

    /*
     * Варианты шагов для автоподбора. Пусто — используется steps.
     *
     * Зачем: у движка нет обратной связи (он видит только исходящий
     * трафик и не может узнать, что DPI порвал соединение). Поэтому
     * подбор идёт «слепо», но по делу: браузер сам повторяет
     * соединение после обрыва, и каждое новое соединение к тому же
     * домену получает СЛЕДУЮЩИЙ вариант.
     *
     * Порядок задаётся в JSON полем "variants": [ {"steps":[...]}, ... ].
     */
    std::vector<std::vector<Step>> variants;
};

// ---- разбор одиночного файла стратегии ----
namespace ra {

inline std::string field(const std::string &o, const std::string &k,
                         const std::string &from = "") {
    std::string key = "\"" + k + "\"";
    size_t start = 0;
    if (!from.empty()) {
        size_t p = o.find("\"" + from + "\"");
        if (p != std::string::npos) start = p;
    }
    size_t i = o.find(key, start);
    if (i == std::string::npos) return "";
    size_t c = o.find(':', i);
    if (c == std::string::npos) return "";
    size_t p = c + 1;
    while (p < o.size() && isspace((unsigned char)o[p])) p++;
    if (p >= o.size()) return "";
    if (o[p] == '"') {
        size_t e = p + 1;
        while (e < o.size() && o[e] != '"') {
            if (o[e] == '\\') e++;
            e++;
        }
        return o.substr(p + 1, e - p - 1);
    }
    if (o[p] == 't' || o[p] == 'f') {
        return o.compare(p, 4, "true") == 0 ? "true" : "false";
    }
    size_t e = p;
    while (e < o.size() && o[e] != ',' && o[e] != '}' && o[e] != '\n') e++;
    std::string v = o.substr(p, e - p);
    while (!v.empty() && isspace((unsigned char)v.back())) v.pop_back();
    return v;
}

inline size_t match_brace(const std::string &s, size_t open) {
    int depth = 0;
    bool inStr = false;
    for (size_t i = open; i < s.size(); i++) {
        char c = s[i];
        if (c == '\\' && inStr) { i++; continue; }
        if (c == '"') { inStr = !inStr; continue; }
        if (inStr) continue;
        if (c == '{') depth++;
        else if (c == '}') { depth--; if (depth == 0) return i; }
    }
    return std::string::npos;
}

inline bool parse_file(const std::string &path, Strategy &st) {
    std::ifstream f(path);
    if (!f) return false;
    std::stringstream ss;
    ss << f.rdbuf();
    std::string txt = ss.str();

    // убираем строки-комментарии, чтобы не сбить разбор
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

    size_t brace = clean.find('{');
    if (brace == std::string::npos) return false;
    std::string body = clean.substr(brace);

    st.name = field(body, "name");
    st.description = field(body, "description");
    st.match = field(body, "match");
    if (st.match.empty()) st.match = "hosts";
    st.items = field(body, "items");
    std::string en = field(body, "enabled");
    st.enabled = (en != "false");
    std::string pr = field(body, "priority");
    if (!pr.empty()) st.priority = atoi(pr.c_str());
    st.file = path;

    /*
     * Разбор одного объекта шага {"action": "...", ...}.
     * Вынесено отдельно: тем же кодом читаются и "steps", и "variants".
     */
    auto parse_step = [](const std::string &sb) {
        Step sp;
        sp.action = field(sb, "action");
        sp.sni = field(sb, "sni");
        std::string t = field(sb, "ttl");
        sp.ttl = t.empty() ? 8 : atoi(t.c_str());
        if (sp.ttl <= 0) sp.ttl = 8;
        std::string fr = field(sb, "from");
        if (!fr.empty()) sp.from = fr;
        std::string fl = field(sb, "fooling");
        if (fl.find("ts") != std::string::npos) sp.fooling_ts = true;
        std::string at = field(sb, "at");
        if (!at.empty()) sp.at = at;
        std::string to = field(sb, "to");
        if (!to.empty()) sp.to = to;
        std::string sq = field(sb, "seq");
        if (!sq.empty()) sp.seq = sq;
        sp.seqovl = atoi(field(sb, "seqovl").c_str());
        sp.pattern = field(sb, "pattern");
        std::string md = field(sb, "mode");
        if (!md.empty()) sp.mode = md;
        sp.parts = atoi(field(sb, "parts").c_str());
        if (sp.parts <= 1) sp.parts = 3;
        sp.tamper_mode = field(sb, "tamper");
        sp.pos = atoi(field(sb, "pos").c_str());
        if (sp.pos <= 0) sp.pos = 32;
        return sp;
    };

    /*
     * Читает массив шагов, начиная с '[' на позиции open.
     * Возвращает позицию СРАЗУ ПОСЛЕ закрывающей ']' (или npos).
     */
    auto parse_steps = [&](const std::string &src, size_t open,
                           std::vector<Step> &out) -> size_t {
        int depth = 0;
        bool inStr = false;
        size_t close = std::string::npos;

        // находим закрывающую ']' с учётом вложенных {}
        for (size_t i = open; i < src.size(); i++) {
            char c = src[i];
            if (c == '\\' && inStr) { i++; continue; }
            if (c == '"') { inStr = !inStr; continue; }
            if (inStr) continue;
            if (c == '[') depth++;
            else if (c == ']') { depth--; if (depth == 0) { close = i; break; } }
        }
        if (close == std::string::npos) return std::string::npos;

        size_t k = open + 1;
        while (k < close) {
            size_t so = src.find('{', k);
            if (so == std::string::npos || so >= close) break;
            size_t sc = match_brace(src, so);
            if (sc == std::string::npos || sc > close) break;

            Step sp = parse_step(src.substr(so, sc - so + 1));
            if (!sp.action.empty()) out.push_back(sp);
            k = sc + 1;
        }
        return close + 1;
    };

    /*
     * Основные шаги: "steps": [ ... ].
     * Если поля нет — считается только variants.
     */
    size_t sa = body.find("\"steps\"");
    if (sa != std::string::npos) {
        size_t sarr = body.find('[', sa);
        if (sarr != std::string::npos)
            parse_steps(body, sarr, st.steps);
    }

    /*
     * Варианты: "variants": [ { "steps": [ ... ] }, { "steps": [ ... ] } ]
     *
     * Разбираем вручную: каждый элемент внешнего массива — объект
     * с собственным "steps". Порядок сохраняется как в файле.
     */
    size_t va = body.find("\"variants\"");
    if (va != std::string::npos) {
        size_t varr = body.find('[', va);
        if (varr != std::string::npos) {
            int depth = 0;
            bool inStr = false;
            size_t vclose = std::string::npos;
            for (size_t i = varr; i < body.size(); i++) {
                char c = body[i];
                if (c == '\\' && inStr) { i++; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '[') depth++;
                else if (c == ']') { depth--; if (depth == 0) { vclose = i; break; } }
            }

            if (vclose != std::string::npos) {
                size_t k = varr + 1;
                while (k < vclose) {
                    size_t vo = body.find('{', k);
                    if (vo == std::string::npos || vo >= vclose) break;
                    size_t vc = match_brace(body, vo);
                    if (vc == std::string::npos || vc > vclose) break;

                    std::string vb = body.substr(vo, vc - vo + 1);
                    size_t vs = vb.find("\"steps\"");
                    if (vs != std::string::npos) {
                        size_t vsa = vb.find('[', vs);
                        if (vsa != std::string::npos) {
                            std::vector<Step> one;
                            parse_steps(vb, vsa, one);
                            if (!one.empty()) st.variants.push_back(one);
                        }
                    }
                    k = vc + 1;
                }
            }
        }
    }

    /*
     * Валидность: нужны либо steps, либо хотя бы один вариант.
     * Стратегия без шагов не должна грузиться — иначе домен попадёт
     * к ней и обработается «ничем».
     */
    if (st.steps.empty() && st.variants.empty()) return false;
    return !st.name.empty();
}

} // namespace ra
