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
static constexpr size_t   PROFILE_LEN    = 16;

struct TelemetryView
{
    bool  valid = false;
    int   cpuTemp = 0;
    int   cpuLoad = 0;
    int   cpuClk = 0;
    int   gpuTemp = 0;
    int   gpuLoad = 0;
    int   gpuClk = 0;
    bool  gpuEstimated = false;
    int   ramPct = 0;
    float ramUsed = 0.0f;
    float ramTotal = 0.0f;
    int   ramMts = 0;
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
    char           profile[PROFILE_LEN + 1] = { 0 };
    TelemetryView  tele;
    NetworkView    net;
    AudioView      audio;
    AppAudioView   apps[MAX_APPS];
    uint8_t        appCount = 0;
    MediaView      media;
    ProcessView    procs[MAX_PROCS];
    uint8_t        procCount = 0;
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
    void setMedia(const char* title, const char* artist, bool playing);
    void setProfile(const char* profile);
    void setProcesses(const ProcessView* procs, uint8_t count);
    void setLastError(const char* text);
    void clearLastError();

    // Читання з боку UI.
    void snapshot(AppSnapshot* out);
    bool pcOnline();
    uint32_t millisSincePcRx();

private:
    SemaphoreHandle_t _mtx = nullptr;
    AppSnapshot       _data;
    uint32_t          _lastRxMs = 0;
    bool              _everRx = false;

    void lock();
    void unlock();
};

// Безпечне копіювання UTF-8 без розриву багатобайтної послідовності.
void copyUtf8(char* dst, size_t dstSize, const char* src);

// Єдиний екземпляр стану: створюється в main_app/main.cpp.
extern AppState g_state;
