#include "AppState.hpp"

#include <Arduino.h>
#include <esp_heap_caps.h>
#include <string.h>

#include "AppSerial.hpp"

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

    // Обкладинка живе в PSRAM: 12.8 КБ у внутрішній RAM коштують дорого,
    // а буфер потрібен постійно, не лише під час приймання.
    _artPendingId = 0;
    _artPendingTotal = 0;
    _artChunks = 0;
    _artWritten = 0;

    if (_artBuffer == nullptr)
    {
        _artBuffer = (uint8_t*)heap_caps_malloc(ART_RAW_BYTES, MALLOC_CAP_SPIRAM);
        if (_artBuffer != nullptr)
        {
            _artBufferSize = ART_RAW_BYTES;
            memset(_artBuffer, 0, _artBufferSize);
            logf("[ART] буфер обкладинки: %u байт у PSRAM",
                 (unsigned)_artBufferSize);
        }
        else
        {
            _artBufferSize = 0;
            logLn("[ART] НЕ ВДАЛОСЬ виділити буфер обкладинки в PSRAM, "
                  "обкладинки не прийматимуться");
        }
    }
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

void AppState::setMedia(const char* title, const char* artist, bool playing, int artId)
{
    lock();
    _data.media.valid = true;
    copyUtf8(_data.media.title, sizeof(_data.media.title), title);
    copyUtf8(_data.media.artist, sizeof(_data.media.artist), artist);
    _data.media.playing = playing;
    _data.media.artId = artId > 0 ? artId : 0;
    unlock();
}

void AppState::setProfile(const char* profile, const char* tag, bool autoSwitch)
{
    lock();
    copyUtf8(_data.profile, sizeof(_data.profile), profile);
    copyUtf8(_data.profileTag, sizeof(_data.profileTag), tag);
    _data.autoSwitch = autoSwitch;
    unlock();
}

// Початок нової обкладинки. Старий буфер не чистимо: поки новий
// приймається, UI показує попередню картинку.
bool AppState::beginArt(int id, int width, int height)
{
    if (id <= 0 || _artBuffer == nullptr)
    {
        return false;
    }

    if (width != (int)ART_SIZE || height != (int)ART_SIZE)
    {
        return false;
    }

    lock();
    _artPendingId = id;
    _artPendingTotal = 0;
    _artChunks = 0;
    _artWritten = 0;
    unlock();

    return true;
}

bool AppState::appendArt(int id, int index, int total, const uint8_t* data, size_t len)
{
    if (id <= 0 || data == nullptr || len == 0 || _artBuffer == nullptr)
    {
        return false;
    }

    if (index < 0 || total <= 0 || index >= total)
    {
        return false;
    }

    lock();

    bool idMatches = (_artPendingId == id);
    bool indexMatches = (index == _artChunks);
    bool fits = (_artWritten + len <= _artBufferSize);
    bool copied = false;

    if (idMatches && indexMatches && fits)
    {
        // Пишемо строго послідовно: останній шматок коротший за решту,
        // тому арифметика за індексом дала б зсув. Пропуск або
        // перекриття індексів означає пошкоджений потік - таку
        // обкладинку не приймаємо.
        memcpy(_artBuffer + _artWritten, data, len);
        _artWritten += len;
        _artChunks++;

        if (total > _artPendingTotal)
        {
            _artPendingTotal = total;
        }

        copied = true;
    }

    unlock();

    return copied;
}

void AppState::commitArt(int id, int total)
{
    if (id <= 0 || total <= 0 || _artBuffer == nullptr)
    {
        return;
    }

    lock();

    bool complete = (_artPendingId == id) &&
                    (_artPendingTotal == total) &&
                    (_artChunks >= total) &&
                    (_artWritten == ART_RAW_BYTES);

    if (complete)
    {
        _data.artReady = id;
        _data.artHasPixels = true;
    }

    // Приймання завершене (або зіпсоване): наступний art_begin
    // почне новий цикл з нуля.
    _artPendingId = 0;
    _artPendingTotal = 0;
    _artChunks = 0;
    _artWritten = 0;

    unlock();
}

// Обкладинка зіпсована (пропущений шматок, новий id посеред передачі):
// скидаємо приймання, але вже показану картинку не чіпаємо.
void AppState::abortArt(int id)
{
    lock();
    if (id <= 0 || _artPendingId == id)
    {
        _artPendingId = 0;
        _artPendingTotal = 0;
        _artChunks = 0;
        _artWritten = 0;
    }
    unlock();
}

// ПК явно повідомив, що обкладинки немає: прибираємо і з екрана.
void AppState::clearArt()
{
    lock();
    _artPendingId = 0;
    _artPendingTotal = 0;
    _artChunks = 0;
    _artWritten = 0;

    _data.artReady = 0;
    _data.artHasPixels = false;
    _data.media.artId = 0;
    unlock();
}

bool AppState::copyArtPixels(int id, uint8_t* out, size_t outSize)
{
    if (id <= 0 || out == nullptr || outSize < ART_RAW_BYTES || _artBuffer == nullptr)
    {
        return false;
    }

    lock();
    bool ok = (_data.artReady == id) && _data.artHasPixels;
    if (ok)
    {
        memcpy(out, _artBuffer, ART_RAW_BYTES);
    }
    unlock();

    return ok;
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
