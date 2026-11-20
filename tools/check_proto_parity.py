"""Перевірка, що рядки прошивки (ESP->PC) приймаються парсером Protocol.cs.

Правила взяті з WorkstationControlServer/Communication/Protocol.cs
(TryParseCommand): обов'язкове поле "c", діапазони 0..100, ім'я програми
1..64 байти, дозволені дії media/sys, ліміт рядка 1024 байти.

Запуск: py tools/check_proto_parity.py
"""

import json

MAX_LINE_BYTES = 1024
VALID_MEDIA = {"prev", "next", "toggle"}
VALID_SYS = {"lock", "screenoff", "sleep", "shutdown"}

# Рядки, які прошивка реально формує в SerialLink::txLoop / rxLoop.
FIRMWARE_LINES = [
    '{"c":"hello","fw":"0.2.0","proto":1}',
    '{"c":"pong"}',
    '{"c":"page","p":"dashboard"}',
    '{"c":"page","p":"audio"}',
    '{"c":"page","p":"media"}',
    '{"c":"page","p":"system"}',
    '{"c":"vol","v":0}',
    '{"c":"vol","v":37}',
    '{"c":"vol","v":100}',
    '{"c":"mute","m":0}',
    '{"c":"mute","m":1}',
    '{"c":"micmute","m":1}',
    '{"c":"media","a":"prev"}',
    '{"c":"media","a":"next"}',
    '{"c":"media","a":"toggle"}',
    '{"c":"bright","v":70}',
    '{"c":"sys","a":"lock"}',
    '{"c":"sys","a":"screenoff"}',
    '{"c":"sys","a":"sleep"}',
    '{"c":"sys","a":"shutdown"}',
    '{"c":"app_vol","n":"chrome","v":50}',
    '{"c":"app_mute","n":"chrome","m":1}',
    # Імʼя з лапкою та зворотною скісною рискою після escapeJson.
    '{"c":"app_vol","n":"my\\"app\\\\x","v":12}',
    # Кирилиця в імені програми (UTF-8).
    '{"c":"app_vol","n":"\u0431\u0440\u0430\u0443\u0437\u0435\u0440","v":33}',
]

VALID_PAGES = {"dashboard", "audio", "media", "system", "game", "all", "none"}


def check(line):
    """Повторює логіку TryParseCommand. Повертає (ok, примітка)."""
    raw = line.encode("utf-8")
    if len(raw) > MAX_LINE_BYTES:
        return False, "рядок довший за 1024 байти"

    try:
        root = json.loads(line)
    except json.JSONDecodeError:
        return False, "некоректний JSON"

    if not isinstance(root, dict):
        return False, "корінь не обʼєкт"

    command = root.get("c")
    if not isinstance(command, str) or command == "":
        return False, "немає поля c"

    if command in ("hello", "pong"):
        return True, command

    if command == "page":
        page = root.get("p")
        if not isinstance(page, str):
            return False, "немає поля p"
        if page.strip().lower() not in VALID_PAGES:
            return False, "невідома сторінка " + page
        return True, "page=" + page

    if command == "vol":
        value = root.get("v")
        if not isinstance(value, int) or not 0 <= value <= 100:
            return False, "некоректна гучність"
        return True, "vol=" + str(value)

    if command in ("mute", "micmute"):
        value = root.get("m")
        if value not in (0, 1) or isinstance(value, bool):
            return False, "некоректний mute"
        return True, command + "=" + str(value)

    if command in ("app_vol", "app_mute"):
        name = root.get("n")
        if not isinstance(name, str):
            return False, "немає поля n"
        name = name.strip()
        if not 1 <= len(name.encode("utf-8")) <= 64:
            return False, "імʼя програми поза межами 1..64 байти"
        if command == "app_vol":
            value = root.get("v")
            if not isinstance(value, int) or not 0 <= value <= 100:
                return False, "некоректна гучність програми"
            return True, "app_vol " + name + "=" + str(value)
        value = root.get("m")
        if value not in (0, 1) or isinstance(value, bool):
            return False, "некоректний mute програми"
        return True, "app_mute " + name + "=" + str(value)

    if command == "media":
        action = root.get("a")
        if action not in VALID_MEDIA:
            return False, "некоректна дія media"
        return True, "media=" + action

    if command == "bright":
        value = root.get("v")
        if not isinstance(value, int) or not 0 <= value <= 100:
            return False, "некоректна яскравість"
        return True, "bright=" + str(value)

    if command == "sys":
        action = root.get("a")
        if action not in VALID_SYS:
            return False, "некоректна системна дія"
        return True, "sys=" + action

    return False, "невідома команда " + command


def main():
    failures = 0

    for line in FIRMWARE_LINES:
        ok, note = check(line)
        size = len(line.encode("utf-8"))
        status = "OK  " if ok else "FAIL"
        if not ok:
            failures += 1
        print("%s %4d B  %-34s %s" % (status, size, note, line))

    # Негативні випадки: прошивка не має їх слати, парсер мусить відсіяти.
    negative = [
        ('{"c":"vol","v":101}', "гучність 101"),
        ('{"c":"app_vol","n":"","v":10}', "порожнє імʼя"),
        ('{"c":"media","a":"stop"}', "недозволена дія media"),
        ('{"c":"sys","a":"reboot"}', "недозволена системна дія"),
        ('{"c":"nope"}', "невідома команда"),
        ('{"t":"vol","v":10}', "поле t замість c"),
    ]

    print()
    for line, why in negative:
        ok, note = check(line)
        status = "OK  " if not ok else "FAIL"
        if ok:
            failures += 1
        print("%s відхилено (%s): %s" % (status, why, note))

    print()
    if failures:
        print("ПРОВАЛЕНО перевірок: %d" % failures)
        raise SystemExit(1)

    print("OK: усі рядки прошивки сумісні з Protocol.cs, негативні випадки відсіюються")


if __name__ == "__main__":
    main()
