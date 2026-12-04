#!/usr/bin/env python3
"""Експорт усього вихідного коду проєкту в один файл.

Збирає ПК-частину (C#), прошивку ESP32 (C/C++), скрипти (Python, BAT),
конфігурацію проєкту (csproj, sln, ini, json, manifest, board-файли)
і документацію (md) в один Markdown-файл з підсвіткою синтаксису.

Пропускаються каталоги збірки та залежностей: .git, obj, bin, .pio,
.vs, node_modules, __pycache__. Згенеровані шрифти lv_font_*.c за
замовчуванням пропускаються: це машинний вивід lv_font_conv на тисячі
рядків, а не написаний вручну код. Додати їх — прапорець --fonts.

Запуск:
    py tools/export_all_code.py                 # -> combined_code.md
    py tools/export_all_code.py -o все_кодо.md   # власна назва
    py tools/export_all_code.py --fonts          # разом зі шрифтами
"""

import argparse
import os
import sys
from datetime import datetime

# Корінь проєкту — каталог на один рівень вище tools/.
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# Каталоги, куди не треба заходити взагалі. .vscode — локальні
# налаштування редактора, вони не є кодом проєкту.
SKIP_DIRS = {
    ".git",
    ".vs",
    ".vscode",
    "obj",
    "bin",
    ".pio",
    "node_modules",
    "__pycache__",
    "TestResults",
}

# Приховані каталоги пропускаються, окрім тих, що містять файли проєкту.
ALLOW_HIDDEN_DIRS = {".github"}

# Файли без розширення, які все ж є частиною проєкту.
SPECIAL_FILES = {
    ".gitignore": "text",
    ".gitattributes": "text",
    ".editorconfig": "ini",
}

# Файли за розширенням. Мова використовується для підсвітки в Markdown.
EXTENSIONS = {
    ".cs": "csharp",
    ".cpp": "cpp",
    ".cc": "cpp",
    ".c": "c",
    ".hpp": "cpp",
    ".h": "c",
    ".py": "python",
    ".bat": "bat",
    ".ps1": "powershell",
    ".csproj": "xml",
    ".sln": "text",
    ".ini": "ini",
    ".json": "json",
    ".manifest": "xml",
    ".xml": "xml",
    ".md": "markdown",
    ".csv": "text",
    ".txt": "text",
}

# Файли, які не є вихідним кодом: попередні вивантаження того самого
# коду, а також файли, які генерує сам цей скрипт. Без цього експорт
# вкладав би в себе застарілу копію самого себе.
SKIP_FILES = {
    "combined_code.txt",
    "combined_code.md",
    "export_code.bat",
}

# Порядок груп у підсумковому файлі: від точки входу до інструментів.
GROUPS = [
    ("ПК-частина: точка входу та форма", ["WorkstationControlServer/Program.cs",
                                          "WorkstationControlServer/Form1.cs"]),
    ("ПК-частина: проєкт і маніфест", ["WorkstationControlServer.sln",
                                       "WorkstationControlServer/WorkstationControlServer.csproj",
                                       "WorkstationControlServer/app.manifest",
                                       "WorkstationControlServer/settings.json"]),
    ("ПК-частина: ядро", ["WorkstationControlServer/Core/"]),
    ("ПК-частина: комунікація", ["WorkstationControlServer/Communication/"]),
    ("ПК-частина: датчики", ["WorkstationControlServer/Sensors/"]),
    ("ПК-частина: аудіо", ["WorkstationControlServer/Audio/"]),
    ("ПК-частина: системні дії", ["WorkstationControlServer/SystemActions/"]),
    ("ПК-частина: процеси й моделі", ["WorkstationControlServer/ProcessManagement/",
                                     "WorkstationControlServer/Models/"]),
    ("Прошивка: заголовки", ["firmware/include/"]),
    ("Прошивка: реалізація", ["firmware/src/app/",
                              "firmware/src/main_app/"]),
    ("Прошивка: тестові скетчі", ["firmware/src/display_test/",
                                  "firmware/src/touch_test/"]),
    ("Прошивка: конфігурація", ["firmware/platformio.ini",
                                "firmware/boards/",
                                "firmware/README.md"]),
    ("Тести", ["WorkstationControlServer.Tests/"]),
    ("Інструменти", ["tools/"]),
    ("Документація", ["WorkstationControlServer/plan.md",
                      "WorkstationControlServer/Опис_WorkstationControlServer_ESP32-S3.md",
                      ".gitignore"]),
]


def is_font_file(path):
    """Згенеровані lv_font_conv шрифти: гігантські машинні таблиці."""
    name = os.path.basename(path)
    return name.startswith("lv_font_") and name.endswith(".c")


def should_skip_dir(dirname):
    if dirname in SKIP_DIRS:
        return True

    if dirname.startswith(".") and dirname not in ALLOW_HIDDEN_DIRS:
        return True

    return False


def language_for(name):
    """Мова для підсвітки: спершу точні імена, потім розширення."""
    if name in SPECIAL_FILES:
        return SPECIAL_FILES[name]

    return EXTENSIONS.get(os.path.splitext(name)[1].lower())


def collect_files(include_fonts, exclude=None):
    """Обходить дерево проєкту та повертає відносні шляхи файлів."""
    found = []
    exclude = (exclude or "").replace("\\", "/")

    for current, dirs, files in os.walk(ROOT):
        # Модифікуємо список на місці: os.walk не зайде у пропущені.
        dirs[:] = sorted(d for d in dirs if not should_skip_dir(d))

        for name in sorted(files):
            full = os.path.join(current, name)

            if name in SKIP_FILES:
                continue

            if language_for(name) is None:
                continue

            if not include_fonts and is_font_file(full):
                continue

            rel = os.path.relpath(full, ROOT).replace("\\", "/")

            # Вихідний файл пишеться в корінь проєкту: на повторному
            # запуску він не має потрапляти у власний вміст.
            if exclude and rel == exclude:
                continue

            found.append(rel)

    return found


def read_text(path):
    """UTF-8 з BOM і без, запасний варіант — cp1251."""
    full = os.path.join(ROOT, path)
    try:
        with open(full, "r", encoding="utf-8-sig") as handle:
            return handle.read()
    except UnicodeDecodeError:
        with open(full, "r", encoding="cp1251", errors="replace") as handle:
            return handle.read()


def sort_key(path):
    """Порядок усередині групи: спершу за глибиною, потім за іменем."""
    return (path.count("/"), path.lower())


def build_groups(all_files):
    """Розкладає файли по секціях GROUPS, решту — в «Інше»."""
    used = set()
    groups = []

    for title, patterns in GROUPS:
        matched = []

        for path in all_files:
            if path in used:
                continue

            for pattern in patterns:
                if pattern.endswith("/"):
                    if path.startswith(pattern):
                        matched.append(path)
                        break
                elif path == pattern:
                    matched.append(path)
                    break

        if matched:
            matched.sort(key=sort_key)
            groups.append((title, matched))
            used.update(matched)

    leftovers = sorted((p for p in all_files if p not in used), key=sort_key)
    if leftovers:
        groups.append(("Інше", leftovers))

    return groups


# Огорожі вміщують мову для підсвітки; всередині блока нічого не
# інтерпретується, тому лапки й решітки в коді безпечні.
FENCE = "`" * 3


def write_export(output_path, groups, include_fonts):
    total_files = sum(len(files) for _, files in groups)
    total_bytes = 0

    with open(os.path.join(ROOT, output_path), "w", encoding="utf-8", newline="\n") as out:
        out.write("# Повний вихідний код проєкту WorkstationControlServer + ESP32-S3\n\n")
        out.write("Згенеровано: %s\n\n" % datetime.now().strftime("%Y-%m-%d %H:%M:%S"))
        out.write("Корінь: `%s`\n\n" % ROOT.replace("\\", "/"))
        out.write("Файлів: **%d**\n\n" % total_files)
        out.write("Згенеровані шрифти `lv_font_*.c`: %s\n\n"
                  % ("включено" if include_fonts else "пропущено (див. --fonts)"))
        out.write("Пропущені каталоги збірки: %s\n\n"
                  % ", ".join("`%s`" % d for d in sorted(SKIP_DIRS)))

        # Зміст.
        out.write("## Зміст\n\n")

        # Без якірних посилань: Markdown-якорі для шляхів із "/" і "."
        # різні в різних переглядачах, а звичайний список завжди працює.
        for title, files in groups:
            out.write("- **%s** (%d)\n" % (title, len(files)))
            for path in files:
                out.write("  - `%s`\n" % path)

        out.write("\n---\n\n")

        for title, files in groups:
            out.write("## %s\n\n" % title)

            for path in files:
                content = read_text(path)
                size = len(content.encode("utf-8"))
                total_bytes += size
                lang = language_for(os.path.basename(path)) or "text"
                line_count = content.count("\n") + (0 if content.endswith("\n") else 1)

                # Огорожа тієї самої довжини, що трапляється у вмісті,
                # закрила б блок достроково. Беремо довшу за найдовшу
                # послідовність зворотних лапок у тексті.
                longest = 0
                run = 0
                for char in content:
                    if char == "`":
                        run += 1
                        if run > longest:
                            longest = run
                    else:
                        run = 0

                fence = "`" * max(3, longest + 1)

                out.write("### `%s`\n\n" % path)
                out.write("%d рядків, %d байт\n\n" % (line_count, size))
                out.write("%s%s\n" % (fence, lang))
                out.write(content)
                if not content.endswith("\n"):
                    out.write("\n")
                out.write("%s\n\n" % fence)

    return total_files, total_bytes


def main():
    parser = argparse.ArgumentParser(
        description="Зібрати весь вихідний код проєкту в один Markdown-файл.")
    parser.add_argument("-o", "--output", default="combined_code.md",
                        help="назва вихідного файлу (типово combined_code.md)")
    parser.add_argument("--fonts", action="store_true",
                        help="включити згенеровані lv_font_*.c (сотні КБ)")
    args = parser.parse_args()

    all_files = collect_files(args.fonts, args.output)
    if not all_files:
        print("Не знайдено жодного файлу з кодом")
        return 1

    groups = build_groups(all_files)
    total_files, total_bytes = write_export(args.output, groups, args.fonts)

    print("Файлів: %d, байт: %d" % (total_files, total_bytes))
    print("Записано: %s" % os.path.join(ROOT, args.output))

    for title, files in groups:
        print("  %-42s %d" % (title, len(files)))

    return 0


if __name__ == "__main__":
    sys.exit(main())