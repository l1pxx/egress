/*
 * egrstore.h — загрузка стратегий из ПАПКИ.
 *
 * Каждая стратегия — отдельный .json файл в config/strategies/.
 * Добавил файл -> появилась стратегия. Никакой пересборки.
 *
 * Порядок применения:
 *   1. Сортируем по priority (больше = раньше)
 *   2. Ищем точечную стратегию по домену (match=hosts)
 *   3. Если не нашли — берём универсальную (match=all)
 */
#pragma once
#include "egrstrategy.h"
#include <windows.h>
#include <map>
#include <algorithm>

struct StrategyStore {
    std::vector<Strategy> list;               // все загруженные
    std::map<std::string, Strategy *> by_host; // домен -> стратегия
    std::vector<Strategy *> universal;         // match=all
    std::vector<Strategy *> passes;            // match=hosts + send_orig

    void clear() {
        list.clear();
        by_host.clear();
        universal.clear();
        passes.clear();
    }

    /*
     * Читает все *.json из папки dir.
     * lists_dir — где лежат списки доменов для поля items.
     * Возвращает число загруженных файлов.
     */
    int load_dir(const std::string &dir, const std::string &lists_dir) {
        clear();
        std::string mask = dir + "\\*.json";
        WIN32_FIND_DATAA fd;
        HANDLE h = FindFirstFileA(mask.c_str(), &fd);
        if (h == INVALID_HANDLE_VALUE) return 0;

        int n = 0;
        do {
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
            std::string path = dir + "\\" + fd.cFileName;
            Strategy st;
            if (!ra::parse_file(path, st)) continue;
            if (!st.enabled) continue;
            st.file = fd.cFileName;
            if (st.name.empty()) continue;
            list.push_back(st);
            n++;
        } while (FindNextFileA(h, &fd));
        FindClose(h);

        if (list.empty()) return 0;

        // сортировка по приоритету (больше = раньше)
        std::sort(list.begin(), list.end(),
                  [](const Strategy &a, const Strategy &b) {
                      return a.priority > b.priority;
                  });

        for (Strategy &st : list) {
            if (st.match == "all") {
                universal.push_back(&st);
                continue;
            }
            if (st.items.empty()) continue;
            std::ifstream f(lists_dir + "\\" + st.items);
            std::string line;
            while (std::getline(f, line)) {
                size_t hpos = line.find('#');
                if (hpos != std::string::npos) line = line.substr(0, hpos);
                size_t b = line.find_first_not_of(" \t\r\n");
                if (b == std::string::npos) continue;
                line = line.substr(b);
                while (!line.empty() && isspace((unsigned char)line.back()))
                    line.pop_back();
                if (line.empty()) continue;
                for (auto &c : line) c = (char)tolower((unsigned char)c);
                // priority уже учтён сортировкой: первая запись побеждает
                if (!by_host.count(line)) by_host[line] = &st;
            }
        }
        return n;
    }

    /*
     * Выбирает стратегию для домена sni.
     * Возвращает nullptr, если ни одна не подошла.
     */
    Strategy *find(const std::string &sni) const {
        std::string h = sni;
        for (auto &c : h) c = (char)tolower((unsigned char)c);

        // 1) точное или суффиксное совпадение по списку доменов
        auto it = by_host.find(h);
        if (it != by_host.end()) return it->second;
        for (auto &kv : by_host) {
            const std::string &dom = kv.first;
            if (h.size() > dom.size() &&
                h.compare(h.size() - dom.size(), dom.size(), dom) == 0 &&
                h[h.size() - dom.size() - 1] == '.')
                return kv.second;
        }
        // 2) универсальная стратегия
        if (!universal.empty()) return universal.front();
        return nullptr;
    }

    std::string summary() const {
        std::string r;
        for (const auto &s : list) {
            if (!r.empty()) r += ", ";
            r += s.name;
        }
        return r;
    }
};
