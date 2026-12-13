---

### touch_debug/esp/src/app/SerialLink.cpp

```cpp
#include "SerialLink.hpp"

#include <ArduinoJson.h>
#include <stdio.h>
#include <string.h>

#include "AppSerial.hpp"

// Мінімальний base64-декодер: обкладинка приходить шматками по 512 байт,
// повний декодер із таблицями тут зайвий.
static int base64Value(char ch)
{
    if (ch >= 'A' && ch <= 'Z') return ch - 'A';
    if (ch >= 'a' && ch <= 'z') return ch - 'a' + 26;
    if (ch >= '0' && ch <= '9') return ch - '0' + 52;
    if (ch == '+') return 62;
    if (ch == '/') return 63;
    return -1;
}

static size_t base64Decode(const char* src, uint8_t* dst, size_t dstSize)
{
    if (src == nullptr || dst == nullptr || dstSize == 0)
    {
        return 0;
    }

    size_t out = 0;
    int buffer = 0;
    int bits = 0;

    for (size_t i = 0; src[i] != '\0'; ++i)
    {
        char ch = src[i];
        if (ch == '=')
        {
            break;
        }

        int value = base64Value(ch);
        if (value < 0)
        {
            // Пробіли й переводи рядків у base64 допустимі, решта - помилка.
            if (ch == ' ' || ch == '\r' || ch == '\n' || ch == '\t')
            {
                continue;
            }

            return 0;
        }

        buffer = (buffer << 6) | value;
        bits += 6;

        if (bits >= 8)
        {
            bits -= 8;
            if (out >= dstSize)
            {
                return 0;
            }

            dst[out++] = (uint8_t)((buffer >> bits) & 0xFF);
        }
    }

    return out;
}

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
static constexpr int      QUEUE_LEN = 32;
static constexpr int      PROTO_VERSION = 1;

void SerialLink::begin(AppState* state)
{
    _state = state;
    _queue = xQueueCreate(QUEUE_LEN, sizeof(OutMsg));
    _writeMtx = xSemaphoreCreateMutex();
    _volMtx = xSemaphoreCreateMutex();
    _pendMtx = xSemaphoreCreateMutex();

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
        int available = ProtoSerial.available();
        if (available <= 0)
        {
            vTaskDelay(pdMS_TO_TICKS(2));
            continue;
        }

        while (available-- > 0)
        {
            int value = ProtoSerial.read();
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

        // Потужність: null або -1 означає "датчика немає", і ESP не
        // показує вати. json.is() відрізняє null від 0 Вт.
        JsonVariant cpuPower = cpu["p"];
        view.cpuPower = cpuPower.is<int>() ? cpuPower.as<int>() : -1;

        view.gpuTemp = gpu["temp"] | 0;
        view.gpuLoad = gpu["load"] | 0;
        view.gpuClk = gpu["clk"] | 0;
        view.gpuEstimated = (gpu["est"] | 0) != 0;

        JsonVariant gpuPower = gpu["p"];
        view.gpuPower = gpuPower.is<int>() ? gpuPower.as<int>() : -1;

        copyUtf8(view.time, sizeof(view.time), doc["time"] | "");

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

    if (strcmp(type, "stress") == 0)
    {
        // Пакет "stress" замінює "tele" на вкладках тестів і сеансу,
        // тому містить повний набір полів телеметрії. Інакше частоти,
        // потужність, RAM % і годинник обнулялися б на цих вкладках.
        TelemetryView view;

        view.cpuTemp = doc["cpu_temp"] | 0;
        view.cpuLoad = doc["cpu_load"] | 0;
        view.cpuClk = doc["cpu_clk"] | 0;

        JsonVariant cpuPower = doc["cpu_p"];
        view.cpuPower = cpuPower.is<int>() ? cpuPower.as<int>() : -1;

        view.gpuTemp = doc["gpu_temp"] | 0;
        view.gpuLoad = doc["gpu_load"] | 0;
        view.gpuClk = doc["gpu_clk"] | 0;
        view.gpuEstimated = (doc["gpu_est"] | 0) != 0;

        JsonVariant gpuPower = doc["gpu_p"];
        view.gpuPower = gpuPower.is<int>() ? gpuPower.as<int>() : -1;

        view.ramPct = doc["ram_pct"] | 0;
        view.ramUsed = doc["ram_used"] | 0.0f;
        view.ramTotal = doc["ram_total"] | 0.0f;
        view.ramMts = doc["ram_mts"] | 0;

        view.stressActive = (doc["stress_active"] | 0) != 0;
        view.sessionSec = doc["session_sec"] | 0;
        view.maxCpuTemp = doc["max_cpu_temp"] | 0;
        view.maxGpuTemp = doc["max_gpu_temp"] | 0;
        view.avgCpuLoad = doc["avg_cpu_load"] | 0.0f;
        view.avgGpuLoad = doc["avg_gpu_load"] | 0.0f;

        copyUtf8(view.stress, sizeof(view.stress), doc["stress"] | "");
        copyUtf8(view.time, sizeof(view.time), doc["time"] | "");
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
            _state->setMedia(doc["title"] | "", doc["artist"] | "", playing, doc["art"] | 0);
        }
        return;
    }

    if (strcmp(type, "art_begin") == 0)
    {
        int id = doc["id"] | 0;
        int w = doc["w"] | 0;
        int h = doc["h"] | 0;

        // w = 0 або h = 0 - обкладинки немає: плата прибирає картинку.
        if (id <= 0 || w <= 0 || h <= 0)
        {
            if (_state != nullptr)
            {
                _state->clearArt();
            }
            return;
        }

        if (_state != nullptr)
        {
            _state->beginArt(id, w, h);
        }
        return;
    }

    if (strcmp(type, "art") == 0)
    {
        int id = doc["id"] | 0;
        int index = doc["i"] | -1;
        int total = doc["n"] | 0;
        const char* data = doc["d"] | "";

        if (id <= 0 || index < 0 || total <= 0 || data[0] == '\0')
        {
            return;
        }

        // 512 сирих байт -> 684 символи base64 з запасом на вирівнювання.
        uint8_t decoded[768];
        size_t len = base64Decode(data, decoded, sizeof(decoded));
        if (len == 0)
        {
            _dropCount++;
            return;
        }

        if (_state != nullptr)
        {
            bool ok = _state->appendArt(id, index, total, decoded, len);
            if ((index + 1) >= total)
            {
                if (ok)
                {
                    _state->commitArt(id, total);
                }
                else
                {
                    // Шматок не ліг (новий id або пропуск індексу):
                    // обкладинка вважається зіпсованою і не показується.
                    _state->abortArt(id);
                    _dropCount++;
                }
            }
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

    // Один виклик writeLine: рядок і '\n' ідуть у USB CDC та UART0
    // атомарно, лог не може розірвати JSON-повідомлення.
    ProtoSerial.writeLine(line);
    ProtoSerial.flush();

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
            case OUT_STRESS_START:
            {
                char safe[16];
                escapeJson(safe, sizeof(safe), msg.action);
                snprintf(buffer, sizeof(buffer),
                         "{\"cmd\":\"stress_start\",\"target\":\"%s\"}", safe);
                break;
            }
            case OUT_STRESS_STOP:
                if (msg.action[0] != '\0')
                {
                    snprintf(buffer, sizeof(buffer),
                             "{\"cmd\":\"stress_stop\",\"target\":\"%s\"}", msg.action);
                }
                else
                {
                    snprintf(buffer, sizeof(buffer), "{\"cmd\":\"stress_stop\"}");
                }
                break;
            case OUT_SESSION_RESET:
                snprintf(buffer, sizeof(buffer), "{\"cmd\":\"session_reset\"}");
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

        // Черга порожня: відправляємо коалесовані гучність програм і
        // яскравість. Кожне значення не частіше 50 мс, тому черга не
        // забивається швидкими свайпами ползунків.
        flushCoalesced();
    }
}

void SerialLink::flushCoalesced()
{
    if (_pendMtx == nullptr || _queue == nullptr)
    {
        return;
    }

    uint32_t now = millis();

    // Увесь доступ до відкладених команд — під одним
    // м'ютексом. Інакше sendAppVolume()/sendBrightness() (UI-ядро) могли
    // писати ті самі поля, поки ця функція їх читала й скидала.
    xSemaphoreTake(_pendMtx, portMAX_DELAY);

    // Стан mute має пріоритет над накопиченими повзунками й не втрачається,
    // якщо загальна черга була заповнена.
    // Гучність програм: одна черга на кожну програму, зберігається
    // останнє невідправлене значення.
    if (uxQueueSpacesAvailable(_queue) > 0)
    {
        if (_pendingMute >= 0)
        {
            OutMsg msg;
            msg.type = OUT_MUTE;
            msg.flag = _pendingMute;

            if (xQueueSend(_queue, &msg, 0) == pdTRUE)
            {
                _pendingMute = -1;
            }
        }

        if (_pendingMicMute >= 0 && uxQueueSpacesAvailable(_queue) > 0)
        {
            OutMsg msg;
            msg.type = OUT_MIC_MUTE;
            msg.flag = _pendingMicMute;

            if (xQueueSend(_queue, &msg, 0) == pdTRUE)
            {
                _pendingMicMute = -1;
            }
        }

        for (int i = 0; i < MAX_APPS; ++i)
        {
            if (_pendingAppVol[i].value < 0)
            {
                continue;
            }

            if (now - _pendingAppVol[i].lastSent < VOLUME_MIN_INTERVAL_MS)
            {
                continue;
            }

            OutMsg msg;
            msg.type = OUT_APP_VOLUME;
            msg.value = _pendingAppVol[i].value;
            copyUtf8(msg.name, sizeof(msg.name), _pendingAppVol[i].name);

            if (xQueueSend(_queue, &msg, 0) == pdTRUE)
            {
                _pendingAppVol[i].value = -1;
                _pendingAppVol[i].lastSent = now;
            }
            else
            {
                break;
            }
        }
    }

    // Яскравість: лише останнє значення.
    if (_pendingBrightness >= 0 &&
        now - _lastBrightnessSent >= VOLUME_MIN_INTERVAL_MS &&
        uxQueueSpacesAvailable(_queue) > 0)
    {
        OutMsg msg;
        msg.type = OUT_BRIGHTNESS;
        msg.value = _pendingBrightness;

        if (xQueueSend(_queue, &msg, 0) == pdTRUE)
        {
            _pendingBrightness = -1;
            _lastBrightnessSent = now;
        }
    }

    xSemaphoreGive(_pendMtx);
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
    if (_pendMtx == nullptr)
    {
        return false;
    }

    xSemaphoreTake(_pendMtx, portMAX_DELAY);
    _pendingMute = muted ? 1 : 0;
    xSemaphoreGive(_pendMtx);
    return true;
}

bool SerialLink::sendMicMute(bool muted)
{
    if (_pendMtx == nullptr)
    {
        return false;
    }

    xSemaphoreTake(_pendMtx, portMAX_DELAY);
    _pendingMicMute = muted ? 1 : 0;
    xSemaphoreGive(_pendMtx);
    return true;
}

bool SerialLink::sendAppVolume(const char* name, int volume)
{
    if (name == nullptr || name[0] == '\0')
    {
        return false;
    }

    if (volume < 0)
    {
        volume = 0;
    }
    if (volume > 100)
    {
        volume = 100;
    }

    if (_pendMtx == nullptr)
    {
        return false;
    }

    xSemaphoreTake(_pendMtx, portMAX_DELAY);

    // Коалесценція: перезаписуємо останнє невідправлене значення для цієї
    // програми, щоб швидкі свайпи не забивали чергу.
    int slot = -1;
    int empty = -1;
    for (int i = 0; i < MAX_APPS; ++i)
    {
        if (strcmp(_pendingAppVol[i].name, name) == 0)
        {
            slot = i;
            break;
        }
        if (empty < 0 && _pendingAppVol[i].value < 0)
        {
            empty = i;
        }
    }

    if (slot < 0)
    {
        slot = empty;
    }

    if (slot >= 0)
    {
        copyUtf8(_pendingAppVol[slot].name, sizeof(_pendingAppVol[slot].name), name);
        _pendingAppVol[slot].value = volume;
    }
    else
    {
        // Усі слоти зайняті: відправляємо найстаріший напряму.
        xSemaphoreGive(_pendMtx);

        OutMsg msg;
        msg.type = OUT_APP_VOLUME;
        msg.value = volume;
        copyUtf8(msg.name, sizeof(msg.name), name);
        return enqueue(msg);
    }

    xSemaphoreGive(_pendMtx);
    return true;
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
    if (value < 0)
    {
        value = 0;
    }
    if (value > 100)
    {
        value = 100;
    }

    if (_pendMtx == nullptr)
    {
        return false;
    }

    xSemaphoreTake(_pendMtx, portMAX_DELAY);
    _pendingBrightness = value;
    xSemaphoreGive(_pendMtx);
    return true;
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

bool SerialLink::sendStressStart(const char* target)
{
    if (target == nullptr)
    {
        return false;
    }

    if (strcmp(target, "CPU") != 0 &&
        strcmp(target, "GPU") != 0 &&
        strcmp(target, "RAM") != 0 &&
        strcmp(target, "ALL") != 0)
    {
        return false;
    }

    OutMsg msg;
    msg.type = OUT_STRESS_START;
    copyUtf8(msg.action, sizeof(msg.action), target);
    return enqueue(msg);
}

bool SerialLink::sendStressStop(const char* target)
{
    OutMsg msg;
    msg.type = OUT_STRESS_STOP;

    if (target != nullptr && target[0] != '\0')
    {
        if (strcmp(target, "CPU") != 0 &&
            strcmp(target, "GPU") != 0 &&
            strcmp(target, "RAM") != 0 &&
            strcmp(target, "ALL") != 0)
        {
            return false;
        }

        copyUtf8(msg.action, sizeof(msg.action), target);
    }

    return enqueue(msg);
}

bool SerialLink::sendSessionReset()
{
    OutMsg msg;
    msg.type = OUT_SESSION_RESET;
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
```

---

### touch_debug/esp/include/Display.hpp

```cpp
#pragma once

// Дисплей і тач для прошивки.
//  - lcd() повертає LovyanGFX-пристрій (ILI9488, SPI2, 480x320);
//  - readTouch() віддає вже відкалібровані координати в пікселях;
//  - writePixelsLvgl() конвертує буфер LVGL (RGB565) у формат панелі.

#include <Arduino.h>
#include <LovyanGFX.hpp>
#include <lvgl.h>

namespace display {

void begin();

lgfx::LGFX_Device& lcd();

// true, якщо палець на екрані; x,y - координати в пікселях 480x320.
bool readTouch(int32_t* x, int32_t* y);

// Чи завантажено калібрування з NVS (інакше працює аварійне перетворення).
bool calibrated();

// Відправляє пікселі LVGL на панель з явною конвертацією RGB565 -> RGB888.
// Використовувати ЛИШЕ всередині startWrite()/endWrite().
void writePixelsLvgl(const lv_color_t* color, size_t count);

} // namespace display
```

