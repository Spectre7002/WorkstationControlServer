---

### touch_debug/esp/src/app/Display.cpp

```cpp
#include "Display.hpp"

#include "LGFX_Config.hpp"
#include "AppSerial.hpp"
#include "TouchCalibration.hpp"

namespace display {

namespace {

LGFX s_lcd;
touchcal::Affine s_affine;

// Аварійне перетворення, якщо в NVS немає калібрування:
// XPT2046 віддає 0..4095, вісь Y інвертована відносно екрана.
void rawToScreen(int32_t rawX, int32_t rawY, int32_t* outX, int32_t* outY)
{
    int32_t w = s_lcd.width();
    int32_t h = s_lcd.height();

    int32_t x = (int32_t)((int64_t)rawX * (w - 1) / 4095);
    int32_t y = (int32_t)((int64_t)(4095 - rawY) * (h - 1) / 4095);

    if (x < 0) x = 0;
    if (x > w - 1) x = w - 1;
    if (y < 0) y = 0;
    if (y > h - 1) y = h - 1;

    *outX = x;
    *outY = y;
}

} // namespace

void begin()
{
    s_lcd.init();
    s_lcd.setRotation(LGFX_ROTATION);
    s_lcd.setBrightness(255);

    logf("[DISP] панель %dx%d, invert=%d, write_depth=%d",
         (int)s_lcd.width(), (int)s_lcd.height(),
         LGFX_INVERT != 0 ? 1 : 0,
         (int)s_lcd.getPanel()->getWriteDepth());

    // Калібрування лежить у NVS (namespace touchcal, ключ cal) - той самий
    // запис, що робить touch_test. Без нього працює наближене перетворення.
    if (!touchcal::load(&s_affine))
    {
        logLn("[TOUCH] калібрування в NVS (touchcal/cal) НЕ знайдено, "
              "працює аварійне перетворення, прогнати touch_test");
    }
    else
    {
        logf("[TOUCH] калібрування з NVS: a=%.6f b=%.6f c=%.2f d=%.6f e=%.6f f=%.2f",
             s_affine.a, s_affine.b, s_affine.c,
             s_affine.d, s_affine.e, s_affine.f);
    }
}

lgfx::LGFX_Device& lcd()
{
    return s_lcd;
}

// Панель ILI9488 по SPI працює ТІЛЬКИ в 18-бітному режимі: у
// Panel_ILI948x::setColorDepth_impl будь-яка глибина при bus_spi
// перетворюється на rgb888_3Byte. Якщо передати LVGL-буфер як uint16_t*,
// LovyanGFX побачить збіг глибин (16 == 16) і виставить no_convert = true
// (pixelcopy.inl:44), тобто відправить сирі байти RGB565 у 18-бітний потік.
// Через це чорний стає синім, а білий текст зникає.
//
// Тому конвертуємо явно: RGB565 -> 3 байти R,G,B і віддаємо готовий буфер.
// Кольори при цьому не залежать від того, яку глибину вибрав драйвер.
// Конвертуємо частинами: 480x16 px = 7680 px * 3 байти = 23040 байт.
// Буфер LVGL приходить блоками 480x40, тому один flush іде 2-3 викликами.
// Менший блок береже внутрішню RAM: LVGL-буфери (2 x 480x40 x 2 байти)
// виділяються окремо і теж живуть у внутрішній RAM.
static constexpr size_t MAX_BLOCK_PX = 480 * 16;

// DMA на ESP32-S3 потребує вирівняного буфера у внутрішній RAM.
alignas(16) static uint8_t s_lineBuffer[MAX_BLOCK_PX * 3];
static size_t s_lineBufferPx = 0;

void writePixelsRgb565(const uint16_t* pixels, size_t count, size_t capacityPx)
{
    if (pixels == nullptr || count == 0)
    {
        return;
    }

    if (capacityPx == 0 || capacityPx > MAX_BLOCK_PX)
    {
        capacityPx = MAX_BLOCK_PX;
    }

    // Якщо буфер не підходить, конвертуємо частинами.
    if (s_lineBufferPx < capacityPx)
    {
        s_lineBufferPx = capacityPx;
    }

    size_t offset = 0;
    while (offset < count)
    {
        size_t chunk = count - offset;
        if (chunk > s_lineBufferPx)
        {
            chunk = s_lineBufferPx;
        }

        uint8_t* dst = s_lineBuffer;
        for (size_t i = 0; i < chunk; ++i)
        {
            uint16_t c = pixels[offset + i];

            // RGB565: rrrrrggg gggbbbbb
            uint8_t r = (uint8_t)((c >> 11) & 0x1F);
            uint8_t g = (uint8_t)((c >> 5) & 0x3F);
            uint8_t b = (uint8_t)(c & 0x1F);

            *dst++ = (uint8_t)((r << 3) | (r >> 2));
            *dst++ = (uint8_t)((g << 2) | (g >> 4));
            *dst++ = (uint8_t)((b << 3) | (b >> 2));
        }

        // Явний тип bgr888_t: LovyanGFX бачить 24-бітне джерело і конвертує
        // його у власний порядок байтів панелі, не вважаючи дані "готовими".
        s_lcd.writePixels(reinterpret_cast<const lgfx::bgr888_t*>(s_lineBuffer), chunk);

        offset += chunk;
    }
}

void writePixelsLvgl(const lv_color_t* color, size_t count)
{
    if (color == nullptr)
    {
        return;
    }

    // lv_color_t - обʼєднання з полем full (uint16_t RGB565).
    writePixelsRgb565(&color->full, count, MAX_BLOCK_PX);
}

bool readTouch(int32_t* x, int32_t* y)
{
    lgfx::touch_point_t tp;
    memset(&tp, 0, sizeof(tp));

    if (s_lcd.getTouchRaw(&tp, 1) == 0)
    {
        return false;
    }

    if (s_affine.valid)
    {
        int32_t sx = 0;
        int32_t sy = 0;
        s_affine.mapRaw(tp.x, tp.y, &sx, &sy);

        int32_t w = s_lcd.width();
        int32_t h = s_lcd.height();
        if (sx < 0) sx = 0;
        if (sx > w - 1) sx = w - 1;
        if (sy < 0) sy = 0;
        if (sy > h - 1) sy = h - 1;

        *x = sx;
        *y = sy;
        return true;
    }

    rawToScreen(tp.x, tp.y, x, y);
    return true;
}

bool calibrated()
{
    return s_affine.valid;
}

} // namespace display
```

---

### touch_debug/esp/src/app/AppState.cpp

```cpp
#include "AppState.hpp"

#include <Arduino.h>
#include <esp_heap_caps.h>
#include <string.h>

#include "AppSerial.hpp"

static constexpr uint32_t PC_OFFLINE_MS = 3000;
static constexpr uint16_t TELEMETRY_HISTORY_LEN = 300;

// ПК надсилає "tele" і "stress" окремими пакетами, а на вкладці "all" -
// обидва. Щоб графік не прокручувався вдвічі швидше, історію додаємо
// не частіше ніж раз на секунду.
static constexpr uint32_t TELEMETRY_HISTORY_MIN_MS = 900;

// Статичні кільцеві буфери живуть поза heap і не виділяються на кожен замір.
static uint8_t cpu_temp_history[TELEMETRY_HISTORY_LEN] = { 0 };
static uint8_t gpu_temp_history[TELEMETRY_HISTORY_LEN] = { 0 };
static uint8_t cpu_load_history[TELEMETRY_HISTORY_LEN] = { 0 };
static uint8_t gpu_load_history[TELEMETRY_HISTORY_LEN] = { 0 };
static uint8_t ram_load_history[TELEMETRY_HISTORY_LEN] = { 0 };
static uint16_t telemetry_history_count = 0;
static uint16_t telemetry_history_index = 0;
static uint32_t telemetry_history_last_ms = 0;
static bool telemetry_history_has_sample = false;

// Останній session_sec ІЗ ПАКЕТА stress. Пакети tele цього поля не містять
// і не мають його затирати, інакше скидання сеансу на ПК, поки ESP була
// на іншій вкладці, лишилось би непоміченим.
static int telemetry_session_sec = -1;
static int session_cpu_peak = 0;
static int session_gpu_peak = 0;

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
    // Номер оновлення живе в стані, а не в пакеті: серіалізатор ПК
    // надсилає той самий набір полів, тому інкремент робимо тут.
    uint32_t nextSeq = _data.tele.seq + 1;

    // ПК скинув сеанс: session_sec у пакеті stress починається з нуля.
    // Пакети tele не містять поля stress і не мають впливати на історію.
    bool sessionPacket = view.stress[0] != '\0';
    bool sessionRestarted = false;
    if (sessionPacket)
    {
        if (telemetry_session_sec >= 0 && view.sessionSec < telemetry_session_sec)
        {
            sessionRestarted = true;
        }
        telemetry_session_sec = view.sessionSec;
    }

    _data.tele = view;
    _data.tele.seq = nextSeq;

    if (sessionRestarted)
    {
        telemetry_history_count = 0;
        telemetry_history_index = 0;
        telemetry_history_has_sample = false;
        session_cpu_peak = 0;
        session_gpu_peak = 0;
    }

    // Пік — максимум за весь сеанс, а не за видиме вікно графіка.
    // ПК рахує його сам (max_cpu_temp/max_gpu_temp), але пакети tele
    // цих полів не містять, тому плата тримає максимум і по них.
    int cpuPeak = max(session_cpu_peak, max(view.cpuTemp, view.maxCpuTemp));
    int gpuPeak = max(session_gpu_peak, max(view.gpuTemp, view.maxGpuTemp));
    session_cpu_peak = max(0, cpuPeak);
    session_gpu_peak = max(0, gpuPeak);
    _data.tele.maxCpuTemp = session_cpu_peak;
    _data.tele.maxGpuTemp = session_gpu_peak;

    // Один замір на секунду: пакети tele і stress можуть прийти майже
    // одночасно, а кільцевий буфер має лишатися 300-секундним вікном,
    // як SessionStats.DefaultHistoryCapacity на ПК.
    uint32_t now = millis();
    if (!telemetry_history_has_sample ||
        (uint32_t)(now - telemetry_history_last_ms) >= TELEMETRY_HISTORY_MIN_MS)
    {
        cpu_temp_history[telemetry_history_index] =
            view.cpuTemp > 0 ? (uint8_t)min(view.cpuTemp, 255) : 0;
        gpu_temp_history[telemetry_history_index] =
            view.gpuTemp > 0 ? (uint8_t)min(view.gpuTemp, 255) : 0;
        cpu_load_history[telemetry_history_index] =
            (uint8_t)(view.cpuLoad < 0 ? 0 : min(view.cpuLoad, 100));
        gpu_load_history[telemetry_history_index] =
            (uint8_t)(view.gpuLoad < 0 ? 0 : min(view.gpuLoad, 100));
        ram_load_history[telemetry_history_index] =
            (uint8_t)(view.ramPct < 0 ? 0 : min(view.ramPct, 100));

        telemetry_history_last_ms = now;
        telemetry_history_has_sample = true;
        telemetry_history_index =
            (telemetry_history_index + 1) % TELEMETRY_HISTORY_LEN;
        if (telemetry_history_count < TELEMETRY_HISTORY_LEN)
        {
            telemetry_history_count++;
        }
    }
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
    if (!online)
    {
        out->tele.stressActive = false;
        out->tele.stress[0] = '\0';
    }

    if (telemetry_history_count == 0)
    {
        out->cpuTempHistoryCount = 0;
        out->gpuTempHistoryCount = 0;
        out->loadHistoryCount = 0;
    }
    else
    {
        uint16_t start = telemetry_history_count < TELEMETRY_HISTORY_LEN
            ? 0
            : telemetry_history_index;
        for (uint16_t i = 0; i < telemetry_history_count; i++)
        {
            uint16_t position = (start + i) % TELEMETRY_HISTORY_LEN;
            out->cpuTempHistory[i] = cpu_temp_history[position];
            out->gpuTempHistory[i] = gpu_temp_history[position];
            out->cpuLoadHistory[i] = cpu_load_history[position];
            out->gpuLoadHistory[i] = gpu_load_history[position];
            out->ramLoadHistory[i] = ram_load_history[position];
        }
        out->cpuTempHistoryCount = telemetry_history_count;
        out->gpuTempHistoryCount = telemetry_history_count;
        out->loadHistoryCount = telemetry_history_count;
    }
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
```

