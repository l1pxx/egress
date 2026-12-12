/*
 * egrprofile.h — чтение профилей из config/profiles.json.
 *
 * Минимальный разбор JSON без сторонних библиотек: нужен только
 * один объект профиля с плоскими полями.
 */
#pragma once
#include <string>
#include <map>
#include <vector>
#include <fstream>
#include <sstream>
#include <cstdio>

struct ProfileValues {
    std::map<std::string, std::string> kv;   // все значения как строки

    bool has(const std::string &k) const { return kv.count(k) > 0; }
    std::string get(const std::string &k, const std::string &def = "") const {
        auto it = kv.find(k);
        return it == kv.end() ? def : it->second;
    }
    int get_int(const std::string &k, int def) const {
        auto it = kv.find(k);
        if (it == kv.end() || it->second.empty()) return def;
        return atoi(it->second.c_str());
    }
    bool get_bool(const std::string &k, bool def) const {
        auto it = kv.find(k);
        if (it == kv.end()) return def;
        return it->second == "true" || it->second == "1";
    }
};

class ProfileStore {
public:
    std::string active;
    std::map<std::string, ProfileValues> profiles;
    std::string path;

    bool load(const std::string &filename) {
        path = filename;
        std::ifstream f(filename);
        if (!f) return false;
        std::stringstream ss;
        ss << f.rdbuf();
        std::string txt = ss.str();
        parse(txt);
        return true;
    }

    const ProfileValues *current() const {
        auto it = profiles.find(active);
        return it == profiles.end() ? nullptr : &it->second;
    }

    std::vector<std::string> names() const {
        std::vector<std::string> v;
        for (auto &p : profiles) v.push_back(p.first);
        return v;
    }

private:
    // --- минимальный сканер JSON ---
    static std::string unquote(const std::string &s) {
        std::string out;
        for (size_t i = 0; i < s.size(); i++) {
            if (s[i] == '\\' && i + 1 < s.size()) {
                char c = s[++i];
                out.push_back(c == 'n' ? '\n' : c == 't' ? '\t' : c);
            } else {
                out.push_back(s[i]);
            }
        }
        return out;
    }

    static void skip_ws(const std::string &t, size_t &i) {
        while (i < t.size() && (t[i] == ' ' || t[i] == '\n' || t[i] == '\r' || t[i] == '\t')) i++;
    }

    static std::string read_string(const std::string &t, size_t &i) {
        skip_ws(t, i);
        if (i >= t.size() || t[i] != '"') return "";
        i++;
        std::string raw;
        while (i < t.size() && t[i] != '"') {
            if (t[i] == '\\' && i + 1 < t.size()) raw.push_back(t[i++]);
            raw.push_back(t[i++]);
        }
        i++;  // закрывающая кавычка
        return unquote(raw);
    }

    static std::string read_value(const std::string &t, size_t &i) {
        skip_ws(t, i);
        if (i >= t.size()) return "";
        if (t[i] == '"') return read_string(t, i);
        std::string v;
        while (i < t.size() && t[i] != ',' && t[i] != '}' && t[i] != '\n') {
            if (t[i] != ' ' && t[i] != '\r') v.push_back(t[i]);
            i++;
        }
        return v;
    }

    void parse(const std::string &t) {
        size_t i = 0;
        /*
         * JSON с комментариями (# в начале строки) — начинаем поиск
         * после первой фигурной скобки, чтобы не поймать "active"
         * из текста комментария.
         */
        size_t root = t.find('{');
        if (root == std::string::npos) return;
        size_t a = t.find("\"active\"", root);
        if (a != std::string::npos) {
            i = a + 8;
            skip_ws(t, i);
            if (i < t.size() && t[i] == ':') i++;
            active = read_string(t, i);
        }
        // ищем блок "profiles"
        size_t p = t.find("\"profiles\"", root);
        if (p == std::string::npos) return;
        i = p + 10;
        skip_ws(t, i);
        while (i < t.size() && t[i] != '{') i++;
        i++;  // {
        while (true) {
            skip_ws(t, i);
            if (i >= t.size() || t[i] == '}') break;
            if (t[i] == ',') { i++; continue; }
            std::string name = read_string(t, i);
            skip_ws(t, i);
            if (i < t.size() && t[i] == ':') i++;
            skip_ws(t, i);
            if (i >= t.size() || t[i] != '{') break;
            i++;  // {
            ProfileValues pv;
            while (true) {
                skip_ws(t, i);
                if (i >= t.size() || t[i] == '}') { i++; break; }
                if (t[i] == ',') { i++; continue; }
                std::string key = read_string(t, i);
                skip_ws(t, i);
                if (i < t.size() && t[i] == ':') i++;
                std::string val = read_value(t, i);
                if (!key.empty()) pv.kv[key] = val;
            }
            if (!name.empty()) profiles[name] = pv;
        }
    }
};
