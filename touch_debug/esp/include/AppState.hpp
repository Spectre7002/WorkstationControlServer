#pragma once

// Спільний стан прошивки: заповнюється задачею serial (ядро 0),
// читається задачею UI (ядро 1). Усі поля захищені м'ютексом.

#include <Arduino.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>

static constexpr uint8_t  MAX_APPS       = 8;
static constexpr uint8_t  MAX_PROCS      = 5;
static constexpr size_t   NAME_LEN       = 40;   // байти UTF-8 без \0
static constexpr size_t   TITLE_LEN      = 200;
static constexpr size_t   ARTIST_LEN     = 120;
static constexpr size_t   IP_LEN         = 48;
static constexpr size_t   COUNTRY_LEN    = 32;
// Обкладинка 80x80 RGB565: 12800 байт. Буфер живе в PSRAM і виділяється
// один раз при старті, а не на кожен трек.
static constexpr uint16_t ART_SIZE      = 80;
static constexpr size_t   ART_RAW_BYTES = (size_t)ART_SIZE * ART_SIZE * 2;

static constexpr size_t   TIME_LEN = 8;

struct TelemetryView
{
    bool  valid = false;
    // Лічильник оновлень: UI відрізняє свіжий пакет tele від старого
    // знімка, щоб не скидати локальний відлік годинника на застарілому часі.
    uint32_t seq = 0;
    int   cpuTemp = 0;
    int   cpuLoad = 0;
    int   cpuClk = 0;
    // -1 означає "датчика потужності немає": ESP не показує вати.
    int   cpuPower = -1;
    int   gpuTemp = 0;
    int   gpuLoad = 0;
    int   gpuClk = 0;
    int   gpuPower = -1;
    bool  gpuEstimated = false;
    int   ramPct = 0;
    float ramUsed = 0.0f;
    float ramTotal = 0.0f;
    int   ramMts = 0;
    bool  stressActive = false;
    char  stress[33] = { 0 };
    int   sessionSec = 0;
    int   maxCpuTemp = 0;
    int   maxGpuTemp = 0;
    float avgCpuLoad = 0.0f;
    float avgGpuLoad = 0.0f;
    // "HH:mm" з ПК. Порожній рядок - локальний годинник плати.
    char  time[TIME_LEN + 1] = { 0 };
};

struct NetworkView
{
    bool  valid = false;
    char  app[NAME_LEN + 1] = { 0 };
    char  ip[IP_LEN + 1] = { 0 };
    int   ping = -1;
    char  country[COUNTRY_LEN + 1] = { 0 };
    float downloadMBps = 0.0f;
    float uploadMBps = 0.0f;
};

struct AudioView
{
    bool  valid = false;
    int   volume = 0;
    bool  muted = false;
    bool  micMuted = false;
};

struct AppAudioView
{
    char  name[NAME_LEN + 1] = { 0 };
    int   volume = 0;
    bool  muted = false;
};

struct MediaView
{
    bool  valid = false;
    char  title[TITLE_LEN + 1] = { 0 };
    char  artist[ARTIST_LEN + 1] = { 0 };
    bool  playing = false;
    // Номер обкладинки з поля art. 0 - обкладинки немає.
    int   artId = 0;
};

struct ProcessView
{
    char     name[NAME_LEN + 1] = { 0 };
    uint32_t mb = 0;
};

// Копія стану для UI: знімок робиться під мʼютексом, далі UI працює сам.
struct AppSnapshot
{
    bool           pcOnline = false;
    TelemetryView  tele;
    // 300 замірів по секунді - те саме вікно, що SessionStats.DefaultHistoryCapacity на ПК.
    static constexpr uint16_t TELEMETRY_HISTORY_LEN = 300;
    uint8_t        cpuTempHistory[TELEMETRY_HISTORY_LEN] = { 0 };
    uint8_t        gpuTempHistory[TELEMETRY_HISTORY_LEN] = { 0 };
    uint8_t        cpuLoadHistory[TELEMETRY_HISTORY_LEN] = { 0 };
    uint8_t        gpuLoadHistory[TELEMETRY_HISTORY_LEN] = { 0 };
    uint8_t        ramLoadHistory[TELEMETRY_HISTORY_LEN] = { 0 };
    uint16_t       cpuTempHistoryCount = 0;
    uint16_t       gpuTempHistoryCount = 0;
    uint16_t       loadHistoryCount = 0;
    NetworkView    net;
    AudioView      audio;
    AppAudioView   apps[MAX_APPS];
    uint8_t        appCount = 0;
    MediaView      media;
    ProcessView    procs[MAX_PROCS];
    uint8_t        procCount = 0;
    // Номер обкладинки, яку повністю прийнято і можна показувати.
    int            artReady = 0;
    bool           artHasPixels = false;
    uint32_t       rxLines = 0;
    char           lastError[64] = { 0 };
};

class AppState
{
public:
    void begin();

    // Оновлення з боку serial-задачі.
    void markPcActivity();
    void setTelemetry(const TelemetryView& view);
    void setNetwork(const NetworkView& view);
    void setAudio(int volume, bool muted, bool micMuted);
    void setApps(const AppAudioView* apps, uint8_t count);
    void setMedia(const char* title, const char* artist, bool playing, int artId);
    void setProcesses(const ProcessView* procs, uint8_t count);
    void setLastError(const char* text);
    void clearLastError();

    // Обкладинка. beginArt виділяє буфер у PSRAM і готує приймання;
    // appendArt копіює шматок за індексом, commitArt робить зображення
    // доступним для UI. Якщо id не збігається з поточним - шматок
    // відкидається: недописана обкладинка не має потрапити на екран.
    bool beginArt(int id, int width, int height);
    bool appendArt(int id, int index, int total, const uint8_t* data, size_t len);
    void commitArt(int id, int total);
    void abortArt(int id);
    void clearArt();

    // Читання з боку UI.
    void snapshot(AppSnapshot* out);

    // Прямий доступ до готових пікселів: копіювати 12.8 КБ у знімок
    // на кожен тик UI немає сенсу, тому UI читає буфер за тим самим
    // номером artReady і малює з нього.
    bool copyArtPixels(int id, uint8_t* out, size_t outSize);

    bool pcOnline();
    uint32_t millisSincePcRx();

private:
    SemaphoreHandle_t _mtx = nullptr;
    AppSnapshot       _data;
    uint32_t          _lastRxMs = 0;
    bool              _everRx = false;

    uint8_t* _artBuffer = nullptr;
    size_t   _artBufferSize = 0;
    int      _artPendingId = 0;
    int      _artPendingTotal = 0;
    int      _artChunks = 0;
    size_t   _artWritten = 0;

    void lock();
    void unlock();
};

// Безпечне копіювання UTF-8 без розриву багатобайтної послідовності.
void copyUtf8(char* dst, size_t dstSize, const char* src);

// Єдиний екземпляр стану: створюється в main_app/main.cpp.
extern AppState g_state;
