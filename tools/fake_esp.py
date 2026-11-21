#!/usr/bin/env python3
"""Емулятор ESP для перевірки ПК-сторони без заліза.

Потрібен pyserial:  pip install pyserial
Запуск:             python tools/fake_esp.py COM6 [--baud 921600]
Виртуальная пара:   com0com, ПК подключается к COM5, скрипт — к COM6.

Команды в консоли скрипта:
  page <dashboard|audio|media|system|game|all|none>
  vol <0-100> | mute <0|1> | micmute <0|1>
  app_vol <name> <0-100> | app_mute <name> <0|1>
  media <prev|next|toggle> | bright <0-100>
  sys <lock|screenoff|sleep|shutdown>
  art off            — сообщить ПК, что обложки нет
  raw <json> | quit

Обложка: скрипт сам собирает art_begin + art и печатает итог, поэтому
видно, доходит ли картинка целиком, в правильном порядке и с тем же id,
который ПК прислал в media.
"""

import argparse
import base64
import json
import sys
import threading

try:
    import serial
except ImportError:
    print("Нет pyserial: pip install pyserial")
    sys.exit(1)

write_lock = threading.Lock()
stop_event = threading.Event()
port = None

EXPECTED_ART_BYTES = 80 * 80 * 2

# Стан приёма обложки: те же правила, что в прошивке.
art_state = {
    "id": 0,
    "total": 0,
    "chunks": 0,
    "written": 0,
    "complete": False,
}


def send(obj):
    line = json.dumps(obj, ensure_ascii=False, separators=(",", ":"))
    with write_lock:
        port.write((line + "\n").encode("utf-8"))
        port.flush()
    print("TX " + line, flush=True)


def send_raw(line):
    with write_lock:
        port.write((line + "\n").encode("utf-8"))
        port.flush()
    print("TX " + line, flush=True)


def reset_art():
    art_state["id"] = 0
    art_state["total"] = 0
    art_state["chunks"] = 0
    art_state["written"] = 0
    art_state["complete"] = False


def handle_art_begin(message):
    art_id = int(message.get("id", 0))
    width = int(message.get("w", 0))
    height = int(message.get("h", 0))

    if art_id <= 0 or width <= 0 or height <= 0:
        reset_art()
        print("    ART: обложки нет", flush=True)
        return

    reset_art()
    art_state["id"] = art_id
    print("    ART begin id=%d %dx%d" % (art_id, width, height), flush=True)


def handle_art_chunk(message):
    art_id = int(message.get("id", 0))
    index = int(message.get("i", -1))
    total = int(message.get("n", 0))
    data = message.get("d", "")

    if art_id <= 0 or index < 0 or total <= 0 or not data:
        print("    ART: некорректный шматок", flush=True)
        return

    if art_id != art_state["id"]:
        print("    ART: id %d не совпадает с %d, отбрасываем"
              % (art_id, art_state["id"]), flush=True)
        return

    if index != art_state["chunks"]:
        print("    ART: ожидали шматок %d, пришел %d — поток испорчен"
              % (art_state["chunks"], index), flush=True)
        reset_art()
        return

    try:
        payload = base64.b64decode(data, validate=True)
    except Exception as error:
        print("    ART: base64 ошибка: " + str(error), flush=True)
        reset_art()
        return

    art_state["chunks"] += 1
    art_state["total"] = total
    art_state["written"] += len(payload)

    if index + 1 >= total:
        complete = (art_state["written"] == EXPECTED_ART_BYTES and
                    art_state["chunks"] == total)
        art_state["complete"] = complete
        print("    ART готово id=%d шматків=%d байт=%d %s"
              % (art_id, art_state["chunks"], art_state["written"],
                 "OK" if complete else "РАЗМЕР НЕ СОВПАЛ"), flush=True)


def handle_media(message):
    art_id = message.get("art", 0)
    title = message.get("title", "")
    artist = message.get("artist", "")

    status = "нет"
    if art_id and art_id == art_state["id"]:
        status = "готова" if art_state["complete"] else "ещё не принята"

    if title or artist:
        print("    MEDIA '%s' / '%s' art=%s (%s)"
              % (title, artist, art_id, status), flush=True)
    else:
        print("    MEDIA пусто, art=%s (%s)" % (art_id, status), flush=True)


def handle_pc_line(line):
    print("RX " + line, flush=True)

    try:
        message = json.loads(line)
    except json.JSONDecodeError:
        return

    if not isinstance(message, dict):
        return

    kind = message.get("t")

    if kind == "ping":
        send({"c": "pong"})
    elif kind == "hello":
        print("    PC hello, proto=" + str(message.get("proto")), flush=True)
    elif kind == "err":
        print("    PC error: " + str(message.get("m")), flush=True)
    elif kind == "art_begin":
        handle_art_begin(message)
    elif kind == "art":
        handle_art_chunk(message)
    elif kind == "media":
        handle_media(message)
    elif kind == "prof":
        print("    PROF tag=%s auto=%s label=%s"
              % (message.get("p"), message.get("auto"), message.get("l")),
              flush=True)


def serial_reader():
    buffer = bytearray()

    while not stop_event.is_set():
        try:
            data = port.read(1)
        except serial.SerialException as error:
            print("Порт закрыт: " + str(error), flush=True)
            stop_event.set()
            return

        if not data:
            continue

        if data == b"\n":
            line = bytes(buffer).decode("utf-8", errors="replace").rstrip("\r")
            buffer.clear()
            if line:
                handle_pc_line(line)
            continue

        if len(buffer) < 4096:
            buffer.extend(data)
        else:
            buffer.clear()


def console_reader():
    for raw in sys.stdin:
        raw = raw.strip()
        if not raw:
            continue

        parts = raw.split()
        command = parts[0].lower()

        try:
            if command == "quit":
                stop_event.set()
                return
            if command == "page" and len(parts) == 2:
                send({"c": "page", "p": parts[1]})
            elif command == "vol" and len(parts) == 2:
                send({"c": "vol", "v": int(parts[1])})
            elif command == "mute" and len(parts) == 2:
                send({"c": "mute", "m": int(parts[1])})
            elif command == "micmute" and len(parts) == 2:
                send({"c": "micmute", "m": int(parts[1])})
            elif command == "app_vol" and len(parts) == 3:
                send({"c": "app_vol", "n": parts[1], "v": int(parts[2])})
            elif command == "app_mute" and len(parts) == 3:
                send({"c": "app_mute", "n": parts[1], "m": int(parts[2])})
            elif command == "media" and len(parts) == 2:
                send({"c": "media", "a": parts[1]})
            elif command == "bright" and len(parts) == 2:
                send({"c": "bright", "v": int(parts[1])})
            elif command == "sys" and len(parts) == 2:
                send({"c": "sys", "a": parts[1]})
            elif command == "art" and len(parts) == 2 and parts[1].lower() == "off":
                reset_art()
                print("    ART сброшена (локально)", flush=True)
            elif command == "raw" and len(parts) > 1:
                send_raw(raw[len("raw "):])
            else:
                print("Неизвестная команда: " + raw, flush=True)
        except ValueError:
            print("Нужно число: " + raw, flush=True)


def main():
    global port

    parser = argparse.ArgumentParser(description="Эмулятор ESP для WorkstationControlServer")
    parser.add_argument("port", help="COM-порт, например COM6")
    parser.add_argument("--baud", type=int, default=921600)
    args = parser.parse_args()

    try:
        port = serial.Serial(args.port, args.baud, timeout=0.2)
    except serial.SerialException as error:
        print("Не удалось открыть " + args.port + ": " + str(error))
        return 1

    print("Открыт " + args.port + " @ " + str(args.baud) + ". Команды: page, vol, mute, micmute,", flush=True)
    print("app_vol, app_mute, media, bright, sys, art off, raw, quit. Ctrl+C — выход.", flush=True)

    send({"c": "hello", "fw": "fake", "proto": 1})

    reader = threading.Thread(target=serial_reader, daemon=True)
    reader.start()
    console_reader()

    stop_event.set()
    try:
        port.close()
    except serial.SerialException:
        pass

    return 0


if __name__ == "__main__":
    sys.exit(main())
