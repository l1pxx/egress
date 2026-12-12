/*
 * egrgroups.h — правила по группам доменов.
 *
 * Читает config/groups.json и позволяет для каждого SNI подобрать
 * свою стратегию. Это нужно, потому что разные части одного сервиса
 * ведут себя по-разному: страницам YouTube нужен seqovl, а видео
 * (googlevideo) проходит только с простым разбиением.
 */
#pragma once
#include <string>
#include <vector>
#include <map>
#include <fstream>
#include <sstream>
#include <cstdio>

struct GroupRule {
    std::string name;
    std::string description;
    std::string hosts_file;   // имя файла в lists/
    // стратегия
    int split_pos = -2;
    int seqovl = 568;
    int mode = 1;
    bool fake = true;
    std::string fake_sni = "www.google.com";
    int fake_ttl = 8;
    bool ip_id_zero = false;
    // загруженные домены
    std::vector<std::string> domains;
    bool enabled = true;

    bool match(const std::string &sni) const {
        std::string h = sni;
        for (auto &c : h) c = (char)tolower((unsigned char)c);
        for (const auto &d : domains) {
            if (h.size() >= d.size() && h.compare(h.size() - d.size(), d.size(), d) == 0) {
                if (h.size() == d.size() || h[h.size() - d.size() - 1] == '.') return true;
            }
        }
        return false;
    }
};

class GroupStore {
public:
    std::vector<GroupRule> groups;

    // --- разбор строк JSON ---
    static std::string field(const std::string &obj, const std::string &key) {
        int i = (int)obj.find("\"" + key + "\"");
        if (i < 0) return "";
        int colon = (int)obj.find(':', i);
        if (colon < 0) return "";
        size_t p = colon + 1;
        while (p < obj.size() && isspace((unsigned char)obj[p])) p++;
        if (p >= obj.size()) return "";
        if (obj[p] == '"') {
            size_t e = obj.find('"', p + 1);
            if (e == std::string::npos) return "";
            return obj.substr(p + 1, e - p - 1);
        }
        size_t e = p;
        while (e < obj.size() && obj[e] != ',' && obj[e] != '}' && obj[e] != '\n') e++;
        std::string v = obj.substr(p, e - p);
        while (!v.empty() && isspace((unsigned char)v.back())) v.pop_back();
        return v;
    }

    bool load(const std::string &path, const std::string &lists_dir) {
        std::ifstream f(path);
        if (!f) return false;
        std::stringstream ss;
        ss << f.rdbuf();
        std::string txt = ss.str();

        // отрезаем заготовку до массива groups
        size_t g = txt.find("\"groups\"");
        if (g == std::string::npos) return false;
        size_t arr = txt.find('[', g);
        if (arr == std::string::npos) return false;

        // проходим по объектам групп
        size_t i = arr + 1;
        while (i < txt.size()) {
            size_t open = txt.find('{', i);
            if (open == std::string::npos) break;
            // находим закрывающую с учётом вложенности
            int depth = 0;
            bool inStr = false;
            size_t close = std::string::npos;
            for (size_t k = open; k < txt.size(); k++) {
                char c = txt[k];
                if (c == '\\' && inStr) { k++; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '{') depth++;
                else if (c == '}') { depth--; if (depth == 0) { close = k; break; } }
            }
            if (close == std::string::npos) break;
            std::string body = txt.substr(open, close - open + 1);

            GroupRule r;
            r.name = field(body, "name");
            r.description = field(body, "description");
            r.hosts_file = field(body, "hosts");
            r.enabled = field(body, "enabled") != "false";

            std::string sp = field(body, "split_pos");
            if (sp == "midsld" || sp.empty()) r.split_pos = -2;
            else if (sp == "sni") r.split_pos = -1;
            else if (sp == "endhost") r.split_pos = -3;
            else r.split_pos = atoi(sp.c_str());

            std::string so = field(body, "seqovl");
            if (!so.empty()) r.seqovl = atoi(so.c_str());
            std::string md = field(body, "mode");
            if (!md.empty()) r.mode = atoi(md.c_str());
            r.fake = field(body, "fake") != "false";
            std::string fs = field(body, "fake_sni");
            if (!fs.empty()) r.fake_sni = fs;
            std::string ft = field(body, "fake_ttl");
            if (!ft.empty()) r.fake_ttl = atoi(ft.c_str());
            r.ip_id_zero = field(body, "ip_id_zero") == "true";

            load_domains(r, lists_dir);
            if (!r.name.empty()) groups.push_back(r);
            i = close + 1;
        }
        return !groups.empty();
    }

    const GroupRule *find(const std::string &sni) const {
        for (const auto &g : groups)
            if (g.enabled && g.match(sni)) return &g;
        return nullptr;
    }

    std::string summary() const {
        std::string s;
        for (const auto &g : groups) {
            if (!g.enabled) continue;
            if (!s.empty()) s += ", ";
            s += g.name + "(" + std::to_string(g.domains.size()) + ")";
        }
        return s;
    }

private:
    static void load_domains(GroupRule &r, const std::string &lists_dir) {
        if (r.hosts_file.empty()) return;
        std::string full = lists_dir + "\\" + r.hosts_file;
        std::ifstream f(full);
        if (!f) return;
        std::string line;
        while (std::getline(f, line)) {
            size_t h = line.find('#');
            if (h != std::string::npos) line = line.substr(0, h);
            size_t b = line.find_first_not_of(" \t\r\n");
            if (b == std::string::npos) continue;
            line = line.substr(b);
            while (!line.empty() && isspace((unsigned char)line.back())) line.pop_back();
            if (line.empty()) continue;
            for (auto &c : line) c = (char)tolower((unsigned char)c);
            r.domains.push_back(line);
        }
    }
};

