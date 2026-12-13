#pragma once

// Протокол з ПК по двох портах одночасно (ProtoSerial: USB CDC + UART0/CH340).
//   Задача rx (ядро 0): читає байти, збирає рядки, розбирає JSON, пише в AppState.
//   Задача tx (ядро 1): відправляє команди з черги з троттлінгом 50 мс,
//   для гучності зберігає лише останнє значення.

#include <Arduino.h>
#include <freertos/FreeRTOS.h>
#include <freertos/queue.h>
#include <freertos/task.h>
#include <freertos/semphr.h>

#include "AppState.hpp"

enum OutType : uint8_t
{
    OUT_PAGE = 1,
    OUT_MUTE,
    OUT_MIC_MUTE,
    OUT_APP_VOLUME,
    OUT_APP_MUTE,
    OUT_MEDIA,
    OUT_BRIGHTNESS,
    OUT_SYSTEM,
    OUT_STRESS_START,
    OUT_STRESS_STOP,
    OUT_SESSION_RESET
};

struct OutMsg
{
    uint8_t type = 0;
    int     value = 0;
    uint8_t flag = 0;
    char    name[NAME_LEN + 1] = { 0 };
    char    action[16] = { 0 };
};

class SerialLink
{
public:
    void begin(AppState* state);

    // Команди з UI. Повертають false, якщо черга переповнена.
    bool sendPage(const char* page);
    bool sendVolume(int volume);
    bool sendMute(bool muted);
    bool sendMicMute(bool muted);
    bool sendAppVolume(const char* name, int volume);
    bool sendAppMute(const char* name, bool muted);
    bool sendMedia(const char* action);
    bool sendBrightness(int value);
    bool sendSystem(const char* action);
    bool sendStressStart(const char* target);
    // Порожній target - зупинити всі тести (старий формат stress_stop).
    bool sendStressStop(const char* target = nullptr);
    bool sendSessionReset();

    // Поки користувач тягне ползунок, вхідні vol/apps ігноруються,
    // щоб відлуння з ПК не смикало повзунок під пальцем.
    // Вікно довше за цикл опитування ПК (1 с на MasterAudioChanged),
    // інакше запізнілий пакет відкине повзунок назад після відпускання.
    static constexpr uint32_t ECHO_SUPPRESS_MS = 1200;

    void suppressEcho(uint32_t ms = ECHO_SUPPRESS_MS);
    bool echoSuppressed();

    uint32_t txCount();
    uint32_t rxCount();
    uint32_t droppedCount();

private:
    // Ім'я не LINE_MAX: у xtensa-тулчейні є однойменний системний макрос.
    static constexpr size_t MAX_LINE_BYTES = 2048;

    AppState*       _state = nullptr;
    QueueHandle_t   _queue = nullptr;
    SemaphoreHandle_t _writeMtx = nullptr;

    char     _line[MAX_LINE_BYTES];
    size_t   _lineLen = 0;
    bool     _overflow = false;

    volatile uint32_t _suppressUntil = 0;
    volatile uint32_t _txCount = 0;
    volatile uint32_t _rxCount = 0;
    volatile uint32_t _dropCount = 0;

    // Останнє значення гучності (троттлінг).
    SemaphoreHandle_t _volMtx = nullptr;
    int      _pendingVolume = -1;
    uint32_t _lastVolumeSent = 0;

    // Зберігаємо останній стан mute, гучності програм і яскравості окремо,
    // щоб переповнення черги не відкидало важливі керування.
    SemaphoreHandle_t _pendMtx = nullptr;

    struct PendingAppVol
    {
        char     name[NAME_LEN + 1] = { 0 };
        int      value = -1;
        uint32_t lastSent = 0;
    };

    PendingAppVol _pendingAppVol[MAX_APPS];
    int           _pendingMute = -1;
    int           _pendingMicMute = -1;
    int           _pendingBrightness = -1;
    uint32_t      _lastBrightnessSent = 0;

    static void rxTaskThunk(void* arg);
    static void txTaskThunk(void* arg);

    void rxLoop();
    void txLoop();

    void handleLine(const char* line);
    void writeLine(const char* line);
    bool enqueue(const OutMsg& msg);
    void flushCoalesced();
};

extern SerialLink g_link;
