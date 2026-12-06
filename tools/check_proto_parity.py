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

# PC->ESP tele: прошивка (SerialLink::handleLine) читає cpu.temp/load/clk/p,
# gpu.temp/load/clk/est/p, ram.*, time. -1 або null у p означає
# "датчика потужності немає" - саме так приходять ноутбуки та iGPU.
PC_TELE_LINES = [
    '{"t":"tele","time":"18:42","cpu":{"temp":55,"load":12,"clk":4200,"p":65},'
    '"gpu":{"temp":60,"load":30,"clk":1800,"est":0,"p":120},'
    '"ram":{"pct":48,"used":15.2,"total":32,"mts":3200}}',
    # Ноутбук/iGPU: потужності немає.
    '{"t":"tele","time":"09:05","cpu":{"temp":71,"load":35,"clk":2600,"p":-1},'
    '"gpu":{"temp":68,"load":20,"clk":0,"est":1,"p":-1},'
    '"ram":{"pct":62,"used":9.9,"total":16,"mts":2400}}',
]

TELE_FIELDS = {
    ("cpu", "temp"), ("cpu", "load"), ("cpu", "clk"), ("cpu", "p"),
    ("gpu", "temp"), ("gpu", "load"), ("gpu", "clk"), ("gpu", "est"), ("gpu", "p"),
    ("ram", "pct"), ("ram", "used"), ("ram", "total"), ("ram", "mts"),
}


def check_tele(line):
    """Перевіряє tele-пакет так, як його розбирає прошивка."""
    if len(line.encode("utf-8")) > MAX_LINE_BYTES:
        return False, "рядок довший за 1024 байти"

    try:
        root = json.loads(line)
    except json.JSONDecodeError:
        return False, "некоректний JSON"

    if root.get("t") != "tele":
        return False, "немає t=tele"

    time_text = root.get("time")
    if not (isinstance(time_text, str) and len(time_text) == 5 and time_text[2] == ":"):
        return False, "time не у форматі HH:mm"

    for group, field in TELE_FIELDS:
        node = root.get(group)
        if not isinstance(node, dict) or field not in node:
            return False, "немає %s.%s" % (group, field)

    # p має бути або цілим, або null: прошивка перевіряє is<int>().
    for group in ("cpu", "gpu"):
        power = root[group]["p"]
        if power is not None and not isinstance(power, int):
            return False, "%s.p не число і не null" % group
        if isinstance(power, int) and power < -1:
            return False, "%s.p менше за -1" % group

    cpu_power = root["cpu"]["p"]
    gpu_power = root["gpu"]["p"]
    return True, "time=%s cpuP=%s gpuP=%s" % (
        time_text,
        "немає" if cpu_power in (None, -1) else cpu_power,
        "немає" if gpu_power in (None, -1) else gpu_power)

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

# Той самий набір, що ServerCore.ValidPages у Protocol.cs: "game" мертва.
VALID_PAGES = {"dashboard", "audio", "media", "system", "all", "none"}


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

    print()
    for line in PC_TELE_LINES:
        ok, note = check_tele(line)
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
