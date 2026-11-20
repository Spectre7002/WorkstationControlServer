#include "AppState.hpp"

#include <string.h>

static constexpr uint32_t PC_OFFLINE_MS = 3000;

void copyUtf8(char* dst, size_t dstSize, const char* src)
{
    if (dst == nullptr || dstSize == 0)
    {
        return;
    }

    dst[0] = '\0';
    if (src == nullptr)
    {
        return;
    }

    size_t len = strlen(src);
    if (len >= dstSize)
    {
        // Відступаємо назад, доки не вийдемо на межу символу UTF-8.
        len = dstSize - 1;
        while (len > 0 && (static_cast<unsigned char>(src[len]) & 0xC0) == 0x80)
        {
            --len;
        }
    }

    memcpy(dst, src, len);
    dst[len] = '\0';
}

void AppState::begin()
{
    if (_mtx == nullptr)
    {
        _mtx = xSemaphoreCreateMutex();
    }
    _data = AppSnapshot();
    _lastRxMs = 0;
    _everRx = false;
}

void AppState::lock()
{
    if (_mtx != nullptr)
    {
        xSemaphoreTake(_mtx, portMAX_DELAY);
    }
}

void AppState::unlock()
{
    if (_mtx != nullptr)
    {
        xSemaphoreGive(_mtx);
    }
}

void AppState::markPcActivity()
{
    lock();
    _lastRxMs = millis();
    _everRx = true;
    _data.rxLines++;
    unlock();
}

void AppState::setTelemetry(const TelemetryView& view)
{
    lock();
    _data.tele = view;
    unlock();
}

void AppState::setNetwork(const NetworkView& view)
{
    lock();
    _data.net = view;
    unlock();
}

void AppState::setAudio(int volume, bool muted, bool micMuted)
{
    lock();
    _data.audio.valid = true;
    _data.audio.volume = volume;
    _data.audio.muted = muted;
    _data.audio.micMuted = micMuted;
    unlock();
}

void AppState::setApps(const AppAudioView* apps, uint8_t count)
{
    lock();
    if (count > MAX_APPS)
    {
        count = MAX_APPS;
    }

    for (uint8_t i = 0; i < count; ++i)
    {
        _data.apps[i] = apps[i];
    }
    for (uint8_t i = count; i < MAX_APPS; ++i)
    {
        _data.apps[i] = AppAudioView();
    }
    _data.appCount = count;
    unlock();
}

void AppState::setMedia(const char* title, const char* artist, bool playing)
{
    lock();
    _data.media.valid = true;
    copyUtf8(_data.media.title, sizeof(_data.media.title), title);
    copyUtf8(_data.media.artist, sizeof(_data.media.artist), artist);
    _data.media.playing = playing;
    unlock();
}

void AppState::setProfile(const char* profile)
{
    lock();
    copyUtf8(_data.profile, sizeof(_data.profile), profile);
    unlock();
}

void AppState::setProcesses(const ProcessView* procs, uint8_t count)
{
    lock();
    if (count > MAX_PROCS)
    {
        count = MAX_PROCS;
    }

    for (uint8_t i = 0; i < count; ++i)
    {
        _data.procs[i] = procs[i];
    }
    for (uint8_t i = count; i < MAX_PROCS; ++i)
    {
        _data.procs[i] = ProcessView();
    }
    _data.procCount = count;
    unlock();
}

void AppState::setLastError(const char* text)
{
    lock();
    copyUtf8(_data.lastError, sizeof(_data.lastError), text);
    unlock();
}

void AppState::clearLastError()
{
    lock();
    _data.lastError[0] = '\0';
    unlock();
}

void AppState::snapshot(AppSnapshot* out)
{
    if (out == nullptr)
    {
        return;
    }

    lock();
    *out = _data;
    bool online = _everRx && ((millis() - _lastRxMs) <= PC_OFFLINE_MS);
    out->pcOnline = online;
    unlock();
}

bool AppState::pcOnline()
{
    lock();
    bool online = _everRx && ((millis() - _lastRxMs) <= PC_OFFLINE_MS);
    unlock();
    return online;
}

uint32_t AppState::millisSincePcRx()
{
    lock();
    uint32_t delta = _everRx ? (millis() - _lastRxMs) : UINT32_MAX;
    unlock();
    return delta;
}
