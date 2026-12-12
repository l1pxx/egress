"""
Диагностика сборки: показывает, что видит exe изнутри.

Запуск:
    RAZBLOCK.exe --diag   (выведет в файл diag.txt рядом)
"""
import os
import sys
import traceback


def run_diag():
    out = []
    def p(s):
        out.append(str(s))

    p("=== окружение ===")
    p("sys.executable: %s" % sys.executable)
    p("sys.prefix: %s" % sys.prefix)
    p("frozen: %s" % getattr(sys, "frozen", False))
    p("_MEIPASS: %s" % getattr(sys, "_MEIPASS", "(нет)"))
    p("cwd: %s" % os.getcwd())
    p("")

    p("=== модули ===")
    for name in ("pythonnet", "clr_loader", "webview", "clr"):
        try:
            m = __import__(name)
            p("  %s: %s" % (name, getattr(m, "__file__", "?")))
        except Exception as e:
            p("  %s: ОШИБКА %s: %s" % (name, type(e).__name__, str(e)[:120]))
    p("")

    p("=== pythonnet runtime ===")
    try:
        import pythonnet
        rt = os.path.join(os.path.dirname(pythonnet.__file__), "runtime")
        p("  путь: %s" % rt)
        p("  есть: %s" % os.path.isdir(rt))
        if os.path.isdir(rt):
            for f in os.listdir(rt):
                p("    %s" % f)
    except Exception as e:
        p("  ошибка: %s" % e)
    p("")

    p("=== попытка загрузки CLR ===")
    try:
        import clr
        p("  OK")
    except Exception as e:
        p("  ОШИБКА: %s: %s" % (type(e).__name__, str(e)[:300]))
        p("")
        p(traceback.format_exc())


    p("")
    p("=== окружение .NET ===")
    try:
        import razdiag2
        import io, contextlib
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            import importlib
            importlib.reload(razdiag2)
        p(buf.getvalue())
    except Exception as e:
        p("  ошибка: %s" % e)

    # пишем рядом
    path = os.path.join(os.path.dirname(sys.executable), "diag.txt")
    try:
        with open(path, "w", encoding="utf-8") as f:
            f.write("\n".join(out))
        print("записано: " + path)
    except Exception:
        pass

    return "\n".join(out)


if __name__ == "__main__":
    print(run_diag())
