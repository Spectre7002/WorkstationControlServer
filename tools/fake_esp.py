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
  raw <json> | quit
"""

import argparse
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
    print("app_vol, app_mute, media, bright, sys, raw, quit. Ctrl+C — выход.", flush=True)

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