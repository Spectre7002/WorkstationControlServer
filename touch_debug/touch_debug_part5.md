---

### touch_debug/esp/include/AppState.hpp

```cpp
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
```

---

### touch_debug/esp/include/Ui.hpp

```cpp
#pragma once

// Інтерфейс LVGL: три вкладки (Монитор, Тести, Сеанс),
// великі кнопки й товсті ползунки під керування пальцем.
// Задача UI працює на ядрі 1, оновлює віджети зі знімка AppState.

#include <Arduino.h>

namespace ui {

void begin();
void tick();
void taskThunk(void* arg);

} // namespace ui
```

---

### touch_debug/esp/include/SerialLink.hpp

```cpp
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
```

---

### touch_debug/esp/include/AppSerial.hpp

```cpp
#pragma once

#include <Arduino.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <stdarg.h>
#include <string.h>

// Розділення портів:
//   ARDUINO_USB_MODE=1, ARDUINO_USB_CDC_ON_BOOT=1 (вбудований USB Serial/JTAG):
//     Serial  -> USB CDC (пряме підключення кабелем USB-OTG): протокол з ПК;
//     Serial0 -> UART0 (TTL / CH340, GPIO43 TX / GPIO44 RX, 921600 бод).
//   Протокол дублюється на обох портах, тому плата працює і при прямому
//   USB-підключенні, і через USB-UART перехідник, без перезбирання прошивки.
//
//   Застарілий режим TinyUSB (ARDUINO_USB_CDC_ON_BOOT=0):
//     Serial  -> UART0, USBSerial -> USB CDC.
// Обидва режими підтримуються, щоб можна було повернути USBMSC (віртуальний
// диск) переключенням флагів, не змінюючи код протоколу.

#if ARDUINO_USB_CDC_ON_BOOT
#define PROTO_USB_SERIAL  Serial
#define PROTO_UART_SERIAL Serial0
#else
#define PROTO_UART_SERIAL Serial
#define PROTO_USB_SERIAL  USBSerial
#if !ARDUINO_USB_MODE
#include <USB.h>
#include <USBCDC.h>
extern USBCDC USBSerial;
#endif
#endif

static constexpr uint32_t PROTO_BAUD   = 921600;
static constexpr int      PIN_UART0_RX = 44;
static constexpr int      PIN_UART0_TX = 43;

// USB CDC не є потокобезпечним, а лог пишуть UI-задача, serial-задача
// і Arduino loop. Без м'ютекса рядки перемішуються. Той самий м'ютекс
// використовує ProtoPort, щоб логи не розривали рядки протоколу.
inline SemaphoreHandle_t& logMutex()
{
    static SemaphoreHandle_t mutex = nullptr;
    if (mutex == nullptr)
    {
        mutex = xSemaphoreCreateMutex();
    }
    return mutex;
}

// Протокольний порт: читає з обох транспортів, пише в обидва.
// Жоден із них не є обов'язковим: якщо кабель в USB, UART0 просто
// відправляє байти "в нікуди", і навпаки.
class ProtoPort
{
public:
    void begin()
    {
#if ARDUINO_USB_CDC_ON_BOOT
        // Вбудований USB CDC. Швидкість для USB ігнорується, але
        // залишаємо 921600 для сумісності з налаштуваннями ПК.
        PROTO_USB_SERIAL.begin(PROTO_BAUD);
        PROTO_USB_SERIAL.setTxTimeoutMs(100);
#endif

        // UART0 завжди ініціалізований як другий транспорт (CH340/TTL).
        // Збільшені буфери: на 921600 бод під час парсингу JSON і прийому
        // чанків обкладинок дефолтного буфера не вистачає.
        PROTO_UART_SERIAL.setRxBufferSize(4096);
        PROTO_UART_SERIAL.setTxBufferSize(1024);
        PROTO_UART_SERIAL.begin(PROTO_BAUD, SERIAL_8N1, PIN_UART0_RX, PIN_UART0_TX);

        delay(20);
    }

    int available()
    {
        return PROTO_USB_SERIAL.available() + PROTO_UART_SERIAL.available();
    }

    int read()
    {
        // Спочатку нативний USB: це прямий транспорт USB-OTG.
        if (PROTO_USB_SERIAL.available() > 0)
        {
            int value = PROTO_USB_SERIAL.read();
            if (value >= 0)
            {
                return value;
            }
        }

        if (PROTO_UART_SERIAL.available() > 0)
        {
            return PROTO_UART_SERIAL.read();
        }

        return -1;
    }

    size_t write(const uint8_t* data, size_t len)
    {
        if (data == nullptr || len == 0)
        {
            return 0;
        }

        SemaphoreHandle_t mutex = logMutex();
        if (mutex != nullptr)
        {
            xSemaphoreTake(mutex, portMAX_DELAY);
        }

        size_t written = PROTO_USB_SERIAL.write(data, len);
        PROTO_UART_SERIAL.write(data, len);

        if (mutex != nullptr)
        {
            xSemaphoreGive(mutex);
        }

        return written;
    }

    size_t write(const char* text)
    {
        return (text == nullptr) ? 0 : write((const uint8_t*)text, strlen(text));
    }

    size_t write(const char* text, size_t len)
    {
        return (text == nullptr) ? 0 : write((const uint8_t*)text, len);
    }

    size_t write(uint8_t value)
    {
        return write(&value, 1);
    }

    // Цілий рядок протоколу разом із '\n' під одним м'ютексом:
    // лог не може вклинитися між JSON і його переводом рядка.
    size_t writeLine(const char* line)
    {
        if (line == nullptr)
        {
            return 0;
        }

        SemaphoreHandle_t mutex = logMutex();
        if (mutex != nullptr)
        {
            xSemaphoreTake(mutex, portMAX_DELAY);
        }

        const uint8_t newline = (uint8_t)'\n';
        size_t written = PROTO_USB_SERIAL.write((const uint8_t*)line, strlen(line));
        PROTO_USB_SERIAL.write(&newline, 1);
        PROTO_UART_SERIAL.write((const uint8_t*)line, strlen(line));
        PROTO_UART_SERIAL.write(&newline, 1);

        if (mutex != nullptr)
        {
            xSemaphoreGive(mutex);
        }

        return written;
    }

    void flush()
    {
        SemaphoreHandle_t mutex = logMutex();
        if (mutex != nullptr)
        {
            xSemaphoreTake(mutex, portMAX_DELAY);
        }

        PROTO_USB_SERIAL.flush();
        PROTO_UART_SERIAL.flush();

        if (mutex != nullptr)
        {
            xSemaphoreGive(mutex);
        }
    }

    size_t printf(const char* fmt, ...)
    {
        char buffer[512];
        va_list ap;
        va_start(ap, fmt);
        int length = vsnprintf(buffer, sizeof(buffer), fmt, ap);
        va_end(ap);

        if (length <= 0)
        {
            return 0;
        }

        if ((size_t)length >= sizeof(buffer))
        {
            length = (int)sizeof(buffer) - 1;
        }

        return write((const uint8_t*)buffer, (size_t)length);
    }
};

inline ProtoPort& protoPort()
{
    static ProtoPort port;
    return port;
}

#define ProtoSerial (protoPort())

#if ARDUINO_USB_CDC_ON_BOOT
#define LogSerial Serial
#else
#define LogSerial USBSerial
#endif

inline void testPortsBegin(bool startUsb = true)
{
#if ARDUINO_USB_CDC_ON_BOOT
    // Serial (USB CDC) піднімається всередині ProtoPort::begin().
    (void)startUsb;
#elif !ARDUINO_USB_MODE
    // Застарілий TinyUSB: окремий CDC-ендпоінт для логів.
    USBSerial.begin();
    if (startUsb)
    {
        USB.begin();
    }
#else
    // USB Serial/JTAG, але Serial зайнятий UART0 (CDC_ON_BOOT=0).
    USBSerial.begin(PROTO_BAUD);
    (void)startUsb;
#endif

    ProtoSerial.begin();
}

inline void logLn(const char* text)
{
    SemaphoreHandle_t mutex = logMutex();
    if (mutex != nullptr)
    {
        xSemaphoreTake(mutex, portMAX_DELAY);
    }

    LogSerial.println(text);

    if (mutex != nullptr)
    {
        xSemaphoreGive(mutex);
    }
}

inline void logf(const char* fmt, ...)
{
    char buf[256];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);

    SemaphoreHandle_t mutex = logMutex();
    if (mutex != nullptr)
    {
        xSemaphoreTake(mutex, portMAX_DELAY);
    }

    LogSerial.println(buf);

    if (mutex != nullptr)
    {
        xSemaphoreGive(mutex);
    }
}

// Перевірка PSRAM: етап 5 виділяє там буфери LVGL і обложки, тому
// наявність і розмір PSRAM треба підтвердити ще на етапі 4.
// Повертає розмір у байтах (0 - PSRAM не знайдено).
inline size_t reportPsram(const char* tag)
{
    const size_t total = ESP.getPsramSize();
    const size_t freeB = ESP.getFreePsram();

    if (total == 0)
    {
        logf("[%s] PSRAM: НЕ ЗНАЙДЕНО (перевірте board_build.arduino.memory_type=qio_opi)", tag);
        return 0;
    }

    logf("[%s] PSRAM: %u байт (%.1f MB), вільно %u байт (%.1f MB)",
         tag,
         (unsigned)total, (double)total / (1024.0 * 1024.0),
         (unsigned)freeB, (double)freeB / (1024.0 * 1024.0));

    if (total < (size_t)(7u * 1024u * 1024u))
    {
        logf("[%s] PSRAM: очікувалось 8 MB, отримано менше", tag);
    }

    return total;
}

// Один навмисний рядок у протокольний порт: перевірка, що порт живий.
inline void protoProbe(const char* tag)
{
    ProtoSerial.printf("{\"boot\":\"%s\"}\n", tag);
    ProtoSerial.flush();
}

// Періодичне "серце" у протокольний порт (лише для тестових скетчів).
inline void protoHeartbeat(uint32_t counter)
{
    ProtoSerial.printf("{\"hb\":%lu}\n", (unsigned long)counter);
    ProtoSerial.flush();
}
```

---

### touch_debug/esp/include/TouchCalibration.hpp

```cpp
#pragma once

// Афінне перетворення "сирі значення тача -> пікселі екрана" з калібруванням
// по чотирьох кутах і збереженням у NVS (Preferences).
// Використовується скетчем touch_test (етап 4) і прошивкою (етап 5).
//
// Порог точності - 25 px: інтерфейс керується пальцем, тому надмірна
// точність не потрібна, а помилкові відмови калібрування дратують.

#include <Arduino.h>
#include <Preferences.h>
#include <math.h>
#include <string.h>

namespace touchcal {

static constexpr const char* NVS_NAMESPACE = "touchcal";
static constexpr uint32_t    NVS_MAGIC     = 0x54434C31; // "TCL1"
static constexpr uint8_t     MAX_POINTS    = 4;

// x_screen = a * x_raw + b * y_raw + c
// y_screen = d * x_raw + e * y_raw + f
struct Affine
{
    float   a = 0.0f;
    float   b = 0.0f;
    float   c = 0.0f;
    float   d = 0.0f;
    float   e = 0.0f;
    float   f = 0.0f;
    bool    valid = false;
    uint8_t points = 0;

    void mapRaw(int32_t rawX, int32_t rawY, int32_t* outX, int32_t* outY) const
    {
        *outX = (int32_t)lroundf(a * (float)rawX + b * (float)rawY + c);
        *outY = (int32_t)lroundf(d * (float)rawX + e * (float)rawY + f);
    }
};

struct RawPoint
{
    int32_t rawX;
    int32_t rawY;
    int32_t screenX;
    int32_t screenY;
};

// Рішення системи 3x3 методом Крамера. Повертає false для виродженої матриці.
inline bool solve3x3(const double m[3][3], const double v[3], double out[3])
{
    double det = m[0][0] * (m[1][1] * m[2][2] - m[1][2] * m[2][1])
               - m[0][1] * (m[1][0] * m[2][2] - m[1][2] * m[2][0])
               + m[0][2] * (m[1][0] * m[2][1] - m[1][1] * m[2][0]);

    if (fabs(det) < 1e-9)
    {
        return false;
    }

    for (int col = 0; col < 3; ++col)
    {
        double t[3][3];
        for (int r = 0; r < 3; ++r)
        {
            for (int c = 0; c < 3; ++c)
            {
                t[r][c] = (c == col) ? v[r] : m[r][c];
            }
        }
        double d = t[0][0] * (t[1][1] * t[2][2] - t[1][2] * t[2][1])
                 - t[0][1] * (t[1][0] * t[2][2] - t[1][2] * t[2][0])
                 + t[0][2] * (t[1][0] * t[2][1] - t[1][1] * t[2][0]);
        out[col] = d / det;
    }

    return true;
}

// МНК-підгонка афінних коефіцієнтів за 3..4 точками (нормальні рівняння).
inline bool fit(const RawPoint* pts, uint8_t count, Affine* out)
{
    if (count < 3 || out == nullptr)
    {
        return false;
    }

    double m[3][3] = { {0, 0, 0}, {0, 0, 0}, {0, 0, 0} };
    double vx[3]   = {0, 0, 0};
    double vy[3]   = {0, 0, 0};

    for (uint8_t i = 0; i < count; ++i)
    {
        const double basis[3] = { (double)pts[i].rawX, (double)pts[i].rawY, 1.0 };
        for (int r = 0; r < 3; ++r)
        {
            for (int c = 0; c < 3; ++c)
            {
                m[r][c] += basis[r] * basis[c];
            }
            vx[r] += basis[r] * (double)pts[i].screenX;
            vy[r] += basis[r] * (double)pts[i].screenY;
        }
    }

    double sx[3];
    double sy[3];
    if (!solve3x3(m, vx, sx) || !solve3x3(m, vy, sy))
    {
        return false;
    }

    out->a = (float)sx[0];
    out->b = (float)sx[1];
    out->c = (float)sx[2];
    out->d = (float)sy[0];
    out->e = (float)sy[1];
    out->f = (float)sy[2];
    out->points = count;
    out->valid = true;

    // Санітарна перевірка: масштаб має бути додатним і розумним.
    float scaleX = fabsf(out->a) + fabsf(out->b);
    float scaleY = fabsf(out->d) + fabsf(out->e);
    if (scaleX < 1e-6f || scaleY < 1e-6f || scaleX > 10.0f || scaleY > 10.0f)
    {
        out->valid = false;
        return false;
    }

    return true;
}

struct StoredBlob
{
    uint32_t magic;
    Affine   affine;
    RawPoint points[MAX_POINTS];
    uint8_t  count;
    uint8_t  reserved[3];
};

inline bool load(Affine* out)
{
    Preferences prefs;
    if (!prefs.begin(NVS_NAMESPACE, true))
    {
        return false;
    }

    StoredBlob blob;
    size_t got = prefs.getBytes("cal", &blob, sizeof(blob));
    prefs.end();

    if (got != sizeof(blob) || blob.magic != NVS_MAGIC || !blob.affine.valid)
    {
        return false;
    }

    *out = blob.affine;
    return true;
}

inline bool save(const Affine& affine, const RawPoint* pts, uint8_t count)
{
    StoredBlob blob;
    memset(&blob, 0, sizeof(blob));
    blob.magic   = NVS_MAGIC;
    blob.affine  = affine;
    blob.count   = (count > MAX_POINTS) ? MAX_POINTS : count;
    for (uint8_t i = 0; i < blob.count; ++i)
    {
        blob.points[i] = pts[i];
    }

    Preferences prefs;
    if (!prefs.begin(NVS_NAMESPACE, false))
    {
        return false;
    }
    size_t written = prefs.putBytes("cal", &blob, sizeof(blob));
    prefs.end();
    return written == sizeof(blob);
}

inline void clear()
{
    Preferences prefs;
    if (prefs.begin(NVS_NAMESPACE, false))
    {
        prefs.remove("cal");
        prefs.end();
    }
}

} // namespace touchcal
```

---

### touch_debug/esp/include/LGFX_Config.hpp

```cpp
#pragma once

// Конфігурація LovyanGFX для ESP32-S3-DevKitC-1 N16R8:
//   дисплей ILI9488 3.5" 480x320 на SPI2_HOST (окрема шина);
//   тач XPT2046 на SPI3_HOST (окрема шина, bus_shared = false).
//
// Піни взяті з плану; GPIO 35-37 зайняті octal PSRAM і не використовуються.
// Логічний розмір 480x320 отримується поворотом 1 (нативна панель 320x480).

#define LGFX_USE_V1
#include <LovyanGFX.hpp>

// Частота запису шини дисплея. При артефактах (зсув, сміття) знизити до 27 МГц
// через build_flags: -DLGFX_FREQ_WRITE=27000000
#ifndef LGFX_FREQ_WRITE
#define LGFX_FREQ_WRITE 40000000
#endif

// Інверсія кольорів панелі.
// На цій TN-матриці без інверсії темні кольори світяться синім, а білий текст
// не читається, тому для прошивки увімкнено інверсію.
// Скетч display_test збирається з -DLGFX_INVERT=0, щоб перевірка кольорів
// лишалася валідною.
#ifndef LGFX_INVERT
#define LGFX_INVERT 1
#endif

// Дисплей (ILI9488, SPI2_HOST)
static constexpr int LGFX_PIN_LCD_SCLK = 12;
static constexpr int LGFX_PIN_LCD_MOSI = 11;
static constexpr int LGFX_PIN_LCD_CS   = 10;
static constexpr int LGFX_PIN_LCD_DC   = 8;
static constexpr int LGFX_PIN_LCD_RST  = 9;

// Тач (XPT2046, SPI3_HOST)
static constexpr int LGFX_PIN_TOUCH_SCLK = 16;
static constexpr int LGFX_PIN_TOUCH_MOSI = 15;
static constexpr int LGFX_PIN_TOUCH_MISO = 17;
static constexpr int LGFX_PIN_TOUCH_CS   = 18;
static constexpr int LGFX_PIN_TOUCH_INT  = 47;

// Орієнтація: 1 -> 480x320 (альбомна)
static constexpr uint8_t LGFX_ROTATION = 1;

class LGFX : public lgfx::LGFX_Device
{
    lgfx::Panel_ILI9488 _panel;
    lgfx::Bus_SPI       _bus;
    lgfx::Touch_XPT2046 _touch;

public:
    LGFX()
    {
        // ---- шина дисплея ----
        {
            auto cfg = _bus.config();
            cfg.spi_host    = SPI2_HOST;
            cfg.spi_mode    = 0;
            cfg.freq_write  = LGFX_FREQ_WRITE;
            cfg.freq_read   = 16000000;
            cfg.spi_3wire   = false;   // DC підключений (GPIO 8)
            cfg.use_lock    = true;
            cfg.dma_channel = SPI_DMA_CH_AUTO;
            cfg.pin_sclk    = LGFX_PIN_LCD_SCLK;
            cfg.pin_mosi    = LGFX_PIN_LCD_MOSI;
            cfg.pin_miso    = -1;      // MISO не підключений
            cfg.pin_dc      = LGFX_PIN_LCD_DC;
            _bus.config(cfg);
            _panel.setBus(&_bus);
        }

        // ---- панель ----
        {
            auto cfg = _panel.config();
            cfg.pin_cs          = LGFX_PIN_LCD_CS;
            cfg.pin_rst         = LGFX_PIN_LCD_RST;
            cfg.pin_busy        = -1;
            cfg.panel_width     = 320;   // нативна орієнтація панелі
            cfg.panel_height    = 480;
            cfg.offset_x        = 0;
            cfg.offset_y        = 0;
            cfg.offset_rotation = 0;
            cfg.readable        = false; // читання неможливе без MISO
            cfg.invert          = LGFX_INVERT != 0; // TN-матриця: без інверсії темне світиться синім
            cfg.rgb_order       = false; // якщо червоний/синій переплутані - true
            cfg.dlen_16bit      = false;
            cfg.bus_shared      = false;
            _panel.config(cfg);
        }

        // ---- тач ----
        {
            auto cfg = _touch.config();
            cfg.spi_host   = SPI3_HOST;
            cfg.freq       = 1000000;  // 1 МГц
            cfg.pin_sclk   = LGFX_PIN_TOUCH_SCLK;
            cfg.pin_mosi   = LGFX_PIN_TOUCH_MOSI;
            cfg.pin_miso   = LGFX_PIN_TOUCH_MISO;
            cfg.pin_cs     = LGFX_PIN_TOUCH_CS;
            cfg.pin_int    = LGFX_PIN_TOUCH_INT;
            cfg.bus_shared = false;
            // Діапазон сирих значень; точне калібрування виконує скетч touch_test
            // і зберігає власні коефіцієнти в NVS (Preferences).
            cfg.x_min      = 0;
            cfg.x_max      = 4095;
            cfg.y_min      = 0;
            cfg.y_max      = 4095;
            _touch.config(cfg);
            _panel.setTouch(&_touch);
        }

        setPanel(&_panel);
    }
};
```

