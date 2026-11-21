#include "SerialLink.hpp"

#include <ArduinoJson.h>
#include <stdio.h>
#include <string.h>

#include "AppSerial.hpp"

// Найменування програм і дії приходять з UI, але екранування все одно
// потрібне: лапка або зворотна скісна риска в імені зламала б JSON.
static void escapeJson(char* dst, size_t dstSize, const char* src)
{
    if (dst == nullptr || dstSize == 0)
    {
        return;
    }

    size_t out = 0;
    for (size_t i = 0; src != nullptr && src[i] != '\0' && out + 2 < dstSize; ++i)
    {
        unsigned char ch = (unsigned char)src[i];
        if (ch == '"' || ch == '\\')
        {
            dst[out++] = '\\';
            dst[out++] = (char)ch;
        }
        else if (ch < 0x20)
        {
            // Керуючі символи в іменах процесів не мають сенсу, замінюємо.
            dst[out++] = '?';
        }
        else
        {
            dst[out++] = (char)ch;
        }
    }

    dst[out] = '\0';
}

SerialLink g_link;

static constexpr uint32_t VOLUME_MIN_INTERVAL_MS = 50;
static constexpr uint32_t TX_TICK_MS = 5;
static constexpr int      QUEUE_LEN = 16;
static constexpr int      PROTO_VERSION = 1;

void SerialLink::begin(AppState* state)
{
    _state = state;
    _queue = xQueueCreate(QUEUE_LEN, sizeof(OutMsg));
    _writeMtx = xSemaphoreCreateMutex();
    _volMtx = xSemaphoreCreateMutex();

    xTaskCreatePinnedToCore(rxTaskThunk, "proto_rx", 6144, this, 6, nullptr, 0);
    xTaskCreatePinnedToCore(txTaskThunk, "proto_tx", 4096, this, 5, nullptr, 1);
}

void SerialLink::rxTaskThunk(void* arg)
{
    static_cast<SerialLink*>(arg)->rxLoop();
}

void SerialLink::txTaskThunk(void* arg)
{
    static_cast<SerialLink*>(arg)->txLoop();
}

void SerialLink::rxLoop()
{
    // ESP вітається першим: ПК може бути вже запущений і чекати hello.
    writeLine("{\"c\":\"hello\",\"fw\":\"0.2.0\",\"proto\":1}");

    for (;;)
    {
        int available = Serial0.available();
        if (available <= 0)
        {
            vTaskDelay(pdMS_TO_TICKS(2));
            continue;
        }

        while (available-- > 0)
        {
            int value = Serial0.read();
            if (value < 0)
            {
                break;
            }

            char ch = (char)value;
            if (ch == '\n' || ch == '\r')
            {
                if (_lineLen > 0)
                {
                    _line[_lineLen] = '\0';
                    if (!_overflow)
                    {
                        handleLine(_line);
                    }
                    else
                    {
                        _dropCount++;
                    }
                }
                _lineLen = 0;
                _overflow = false;
                continue;
            }

            if (_lineLen < (MAX_LINE_BYTES - 1))
            {
                _line[_lineLen++] = ch;
            }
            else
            {
                // Рядок задовгий: відкидаємо до найближчого \n, не рвемо памʼять.
                _overflow = true;
            }
        }
    }
}

void SerialLink::handleLine(const char* line)
{
    JsonDocument doc;
    DeserializationError err = deserializeJson(doc, line);
    if (err)
    {
        if (_state != nullptr)
        {
            _state->setLastError("bad json");
        }
        return;
    }

    const char* type = doc["t"] | "";
    if (type[0] == '\0')
    {
        if (_state != nullptr)
        {
            _state->setLastError("missing t");
        }
        return;
    }

    _rxCount++;
    if (_state != nullptr)
    {
        _state->markPcActivity();
    }

    if (strcmp(type, "hello") == 0)
    {
        int proto = doc["proto"] | 0;
        if (proto != PROTO_VERSION)
        {
            logf("[PROTO] версія протоколу ПК=%d, плата=%d", proto, PROTO_VERSION);
        }
        if (_state != nullptr)
        {
            _state->clearLastError();
        }
        return;
    }

    if (strcmp(type, "ping") == 0)
    {
        writeLine("{\"c\":\"pong\"}");
        return;
    }

    if (strcmp(type, "err") == 0)
    {
        const char* message = doc["m"] | "error";
        if (_state != nullptr)
        {
            _state->setLastError(message);
        }
        logf("[PROTO] err від ПК: %s", message);
        return;
    }

    if (strcmp(type, "tele") == 0)
    {
        TelemetryView view;
        JsonObject cpu = doc["cpu"];
        JsonObject gpu = doc["gpu"];
        JsonObject ram = doc["ram"];

        view.cpuTemp = cpu["temp"] | 0;
        view.cpuLoad = cpu["load"] | 0;
        view.cpuClk = cpu["clk"] | 0;

        view.gpuTemp = gpu["temp"] | 0;
        view.gpuLoad = gpu["load"] | 0;
        view.gpuClk = gpu["clk"] | 0;
        view.gpuEstimated = (gpu["est"] | 0) != 0;

        view.ramPct = ram["pct"] | 0;
        view.ramUsed = ram["used"] | 0.0f;
        view.ramTotal = ram["total"] | 0.0f;
        view.ramMts = ram["mts"] | 0;
        view.valid = true;

        if (_state != nullptr)
        {
            _state->setTelemetry(view);
        }
        return;
    }

    if (strcmp(type, "net") == 0)
    {
        NetworkView view;
        copyUtf8(view.app, sizeof(view.app), doc["app"] | "");
        copyUtf8(view.ip, sizeof(view.ip), doc["ip"] | "");
        copyUtf8(view.country, sizeof(view.country), doc["country"] | "");
        view.ping = doc["ping"] | -1;
        view.downloadMBps = doc["dl"] | 0.0f;
        view.uploadMBps = doc["ul"] | 0.0f;
        view.valid = true;

        if (_state != nullptr)
        {
            _state->setNetwork(view);
        }
        return;
    }

    if (strcmp(type, "vol") == 0)
    {
        if (echoSuppressed())
        {
            return;
        }

        int volume = doc["v"] | 0;
        bool muted = (doc["m"] | 0) != 0;
        bool mic = (doc["mic"] | 0) != 0;

        if (_state != nullptr)
        {
            _state->setAudio(volume, muted, mic);
        }
        return;
    }

    if (strcmp(type, "apps") == 0)
    {
        if (echoSuppressed())
        {
            return;
        }

        AppAudioView list[MAX_APPS];
        uint8_t count = 0;

        JsonArray array = doc["list"];
        for (JsonVariant item : array)
        {
            if (count >= MAX_APPS)
            {
                break;
            }

            copyUtf8(list[count].name, sizeof(list[count].name), item["n"] | "");
            list[count].volume = item["v"] | 0;
            list[count].muted = (item["m"] | 0) != 0;
            count++;
        }

        if (_state != nullptr)
        {
            _state->setApps(list, count);
        }
        return;
    }

    if (strcmp(type, "media") == 0)
    {
        // Поле play може прийти і числом (1/0), і bool (true/false):
        // System.Text.Json на ПК серіалізує bool як true/false, а тести
        // й старі версії прошивки надсилали 1/0. Приймаємо обидві форми.
        bool playing = false;
        JsonVariant play = doc["play"];
        if (play.is<bool>())
        {
            playing = play.as<bool>();
        }
        else if (play.is<int>())
        {
            playing = play.as<int>() != 0;
        }
        else if (play.is<const char*>())
        {
            const char* text = play.as<const char*>();
            playing = (text != nullptr) &&
                      (strcmp(text, "1") == 0 || strcmp(text, "true") == 0);
        }

        if (_state != nullptr)
        {
            _state->setMedia(doc["title"] | "", doc["artist"] | "", playing);
        }
        return;
    }

    if (strcmp(type, "prof") == 0)
    {
        if (_state != nullptr)
        {
            _state->setProfile(doc["p"] | "");
        }
        return;
    }

    if (strcmp(type, "procs") == 0)
    {
        ProcessView list[MAX_PROCS];
        uint8_t count = 0;

        JsonArray array = doc["list"];
        for (JsonVariant item : array)
        {
            if (count >= MAX_PROCS)
            {
                break;
            }

            copyUtf8(list[count].name, sizeof(list[count].name), item["n"] | "");
            list[count].mb = item["mb"] | 0u;
            count++;
        }

        if (_state != nullptr)
        {
            _state->setProcesses(list, count);
        }
        return;
    }
}

void SerialLink::writeLine(const char* line)
{
    if (line == nullptr)
    {
        return;
    }

    if (_writeMtx != nullptr)
    {
        xSemaphoreTake(_writeMtx, portMAX_DELAY);
    }

    Serial0.write((const uint8_t*)line, strlen(line));
    Serial0.write('\n');
    Serial0.flush();

    if (_writeMtx != nullptr)
    {
        xSemaphoreGive(_writeMtx);
    }

    _txCount++;
}

bool SerialLink::enqueue(const OutMsg& msg)
{
    if (_queue == nullptr)
    {
        return false;
    }

    if (xQueueSend(_queue, &msg, 0) != pdTRUE)
    {
        _dropCount++;
        return false;
    }

    return true;
}

void SerialLink::txLoop()
{
    for (;;)
    {
        OutMsg msg;
        if (xQueueReceive(_queue, &msg, pdMS_TO_TICKS(TX_TICK_MS)) == pdTRUE)
        {
            char buffer[256];

            switch (msg.type)
            {
            case OUT_PAGE:
                snprintf(buffer, sizeof(buffer), "{\"c\":\"page\",\"p\":\"%s\"}", msg.action);
                break;
            case OUT_MUTE:
                snprintf(buffer, sizeof(buffer), "{\"c\":\"mute\",\"m\":%d}", msg.flag ? 1 : 0);
                break;
            case OUT_MIC_MUTE:
                snprintf(buffer, sizeof(buffer), "{\"c\":\"micmute\",\"m\":%d}", msg.flag ? 1 : 0);
                break;
            case OUT_APP_VOLUME:
            {
                char safe[NAME_LEN * 2 + 1];
                escapeJson(safe, sizeof(safe), msg.name);
                snprintf(buffer, sizeof(buffer), "{\"c\":\"app_vol\",\"n\":\"%s\",\"v\":%d}",
                         safe, msg.value);
                break;
            }
            case OUT_APP_MUTE:
            {
                char safe[NAME_LEN * 2 + 1];
                escapeJson(safe, sizeof(safe), msg.name);
                snprintf(buffer, sizeof(buffer), "{\"c\":\"app_mute\",\"n\":\"%s\",\"m\":%d}",
                         safe, msg.flag ? 1 : 0);
                break;
            }
            case OUT_MEDIA:
                snprintf(buffer, sizeof(buffer), "{\"c\":\"media\",\"a\":\"%s\"}", msg.action);
                break;
            case OUT_BRIGHTNESS:
                snprintf(buffer, sizeof(buffer), "{\"c\":\"bright\",\"v\":%d}", msg.value);
                break;
            case OUT_SYSTEM:
                snprintf(buffer, sizeof(buffer), "{\"c\":\"sys\",\"a\":\"%s\"}", msg.action);
                break;
            default:
                continue;
            }

            writeLine(buffer);
            continue;
        }

        // Черга порожня: відправляємо накопичену гучність не частіше 50 мс.
        if (_volMtx != nullptr)
        {
            xSemaphoreTake(_volMtx, portMAX_DELAY);
        }

        int volume = _pendingVolume;
        _pendingVolume = -1;

        if (_volMtx != nullptr)
        {
            xSemaphoreGive(_volMtx);
        }

        if (volume >= 0)
        {
            uint32_t now = millis();
            if (now - _lastVolumeSent >= VOLUME_MIN_INTERVAL_MS)
            {
                _lastVolumeSent = now;

                char buffer[64];
                snprintf(buffer, sizeof(buffer), "{\"c\":\"vol\",\"v\":%d}", volume);
                writeLine(buffer);
            }
            else
            {
                // Занадто часто: повертаємо значення, відправимо на наступному тику.
                if (_volMtx != nullptr)
                {
                    xSemaphoreTake(_volMtx, portMAX_DELAY);
                }
                _pendingVolume = volume;
                if (_volMtx != nullptr)
                {
                    xSemaphoreGive(_volMtx);
                }
                vTaskDelay(pdMS_TO_TICKS(VOLUME_MIN_INTERVAL_MS / 2));
            }
        }
    }
}

bool SerialLink::sendPage(const char* page)
{
    if (page == nullptr || page[0] == '\0')
    {
        return false;
    }

    OutMsg msg;
    msg.type = OUT_PAGE;
    copyUtf8(msg.action, sizeof(msg.action), page);
    return enqueue(msg);
}

bool SerialLink::sendVolume(int volume)
{
    if (volume < 0)
    {
        volume = 0;
    }
    if (volume > 100)
    {
        volume = 100;
    }

    if (_volMtx != nullptr)
    {
        xSemaphoreTake(_volMtx, portMAX_DELAY);
    }
    _pendingVolume = volume;
    if (_volMtx != nullptr)
    {
        xSemaphoreGive(_volMtx);
    }

    return true;
}

bool SerialLink::sendMute(bool muted)
{
    OutMsg msg;
    msg.type = OUT_MUTE;
    msg.flag = muted ? 1 : 0;
    return enqueue(msg);
}

bool SerialLink::sendMicMute(bool muted)
{
    OutMsg msg;
    msg.type = OUT_MIC_MUTE;
    msg.flag = muted ? 1 : 0;
    return enqueue(msg);
}

bool SerialLink::sendAppVolume(const char* name, int volume)
{
    if (name == nullptr || name[0] == '\0')
    {
        return false;
    }

    OutMsg msg;
    msg.type = OUT_APP_VOLUME;
    msg.value = volume;
    copyUtf8(msg.name, sizeof(msg.name), name);
    return enqueue(msg);
}

bool SerialLink::sendAppMute(const char* name, bool muted)
{
    if (name == nullptr || name[0] == '\0')
    {
        return false;
    }

    OutMsg msg;
    msg.type = OUT_APP_MUTE;
    msg.flag = muted ? 1 : 0;
    copyUtf8(msg.name, sizeof(msg.name), name);
    return enqueue(msg);
}

bool SerialLink::sendMedia(const char* action)
{
    if (action == nullptr || action[0] == '\0')
    {
        return false;
    }

    OutMsg msg;
    msg.type = OUT_MEDIA;
    copyUtf8(msg.action, sizeof(msg.action), action);
    return enqueue(msg);
}

bool SerialLink::sendBrightness(int value)
{
    OutMsg msg;
    msg.type = OUT_BRIGHTNESS;
    msg.value = value;
    return enqueue(msg);
}

bool SerialLink::sendSystem(const char* action)
{
    if (action == nullptr || action[0] == '\0')
    {
        return false;
    }

    OutMsg msg;
    msg.type = OUT_SYSTEM;
    copyUtf8(msg.action, sizeof(msg.action), action);
    return enqueue(msg);
}

void SerialLink::suppressEcho(uint32_t ms)
{
    _suppressUntil = millis() + ms;
}

bool SerialLink::echoSuppressed()
{
    return (int32_t)(millis() - _suppressUntil) < 0;
}

uint32_t SerialLink::txCount()
{
    return _txCount;
}

uint32_t SerialLink::rxCount()
{
    return _rxCount;
}

uint32_t SerialLink::droppedCount()
{
    return _dropCount;
}
