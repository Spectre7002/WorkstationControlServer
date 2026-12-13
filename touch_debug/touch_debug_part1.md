# touch_debug - исходники тачскрина, дисплея/ориентации, обработки нажатий и доставки команд ESP32-S3 <-> ПК

## Структура

```text
touch_debug/
  touch_debug.md            (этот файл)
  esp/                      ESP32-S3 (PlatformIO)
    platformio.ini
    src/
      main_app/main.cpp     основная прошивка
      touch_test/main.cpp   тест тача + калибровка
      display_test/main.cpp тест дисплея/ориентации
      app/
        Display.cpp         дисплей, ориентация, чтение тача
        AppState.cpp        состояние/телеметрия
        Ui.cpp              LVGL-UI, lv_indev, нажатия кнопок
        SerialLink.cpp      протокол Serial с ПК (rx/tx)
    include/
      Display.hpp, AppState.hpp, Ui.hpp, SerialLink.hpp,
      AppSerial.hpp, TouchCalibration.hpp, LGFX_Config.hpp
  pc/                       ПК-сервер WorkstationControlServer (C#)
    Communication/DeviceBridge.cs
    Communication/SerialManager.cs
    Core/ServerCore.cs
```

---

### touch_debug/esp/platformio.ini

```ini
; PlatformIO project: ESP32-S3-DevKitC-1 N16R8 (16 MB flash, 8 MB octal PSRAM)
; Дисплей: ILI9488 3.5" 480x320 (SPI2_HOST), тач: XPT2046 (SPI3_HOST).
;
; Етап 4: перевірка заліза двома окремими скетчами.
;   pio run -e display_test -t upload
;   pio run -e touch_test   -t upload
;
; Порти:
;   Serial  -> вбудований USB CDC ESP32-S3 (USB-OTG, "USB JTAG/serial debug unit"):
;              основний протокол з ПК при прямому підключенні кабелем USB;
;   Serial0 -> UART0 (TTL / CH340, GPIO43 TX / GPIO44 RX, 921600 бод):
;              той самий протокол для підключення через USB-UART перехідник.
; Прошивка слухає й відповідає на обох портах одночасно (див. AppSerial.hpp).
; ARDUINO_USB_MODE=1 + ARDUINO_USB_CDC_ON_BOOT=1 вмикають вбудований USB
; Serial/JTAG, тому стандартний Serial працює через USB, а не лише UART0.
; USBMSC (віртуальний диск) доступний лише в режимі TinyUSB (ARDUINO_USB_MODE=0)
; і в цій конфігурації вимкнений.
; Ядро Arduino не пише свої логи в UART0: CORE_DEBUG_LEVEL=0.

[env]
platform = espressif32@6.9.0
framework = arduino
; Власний board-файл: штатний esp32-s3-devkitc-1 описує N8 без PSRAM.
; boards/esp32-s3-devkitc-1-n16r8.json - 16 MB QIO flash + 8 MB OPI PSRAM.
board = esp32-s3-devkitc-1-n16r8
board_build.mcu = esp32s3
board_build.f_cpu = 240000000L
board_build.flash_size = 16MB
board_build.partitions = partitions.csv
; qio_opi: flash в QIO, PSRAM в OPI (для N16R8 з octal PSRAM)
board_build.arduino.memory_type = qio_opi
board_upload.flash_size = 16MB
build_flags =
    -DBOARD_HAS_PSRAM
    ; Вбудований USB Serial/JTAG (USB-OTG): Serial = USB CDC, Serial0 = UART0.
    -DARDUINO_USB_MODE=1
    -DARDUINO_USB_CDC_ON_BOOT=1
    -DCORE_DEBUG_LEVEL=0
    ; lv_conf.h лежить у include/. Бібліотеки збираються окремо від src,
    ; тому шлях до include/ треба передати явно, інакше LVGL не знайде конфіг
    ; і мовчки підставить свої значення за замовчуванням.
    -I${PROJECT_INCLUDE_DIR}
    -DLV_CONF_INCLUDE_SIMPLE
    ; При артефактах на дисплеї знизити частоту запису до 27 МГц:
    ; -DLGFX_FREQ_WRITE=27000000
monitor_speed = 115200
monitor_filters = esp32_exception_decoder, time
lib_deps =
    lovyan03/LovyanGFX @ ^1.1.16
    ; ~8.3.11 тримає гілку 8.3.x: план фіксує LVGL 8.3, а 8.4 міняє
    ; частину API конфігурації під LVGL 9.
    lvgl/lvgl @ ~8.3.11
    bblanchon/ArduinoJson @ ^7.0.4

; На цій матриці інверсія не потрібна: кольори правильні при LGFX_INVERT=0.
; Усі три env збираються з інверсією = 0, інакше чорний фон стає білим,
; а голуба активна вкладка - оранжевою.
[env:display_test]
build_src_filter = +<display_test/>
build_flags =
    ${env.build_flags}
    -DLGFX_INVERT=0

[env:touch_test]
build_src_filter = +<touch_test/>
build_flags =
    ${env.build_flags}
    -DLGFX_INVERT=0

; Основна прошивка етапу 5: протокол, LVGL-інтерфейс, чотири вкладки.
; Шрифти lv_font_ui_* згенеровані lv_font_conv з Verdana (кирилиця + ASCII).
[env:app]
build_src_filter = +<app/> +<main_app/> +<ui/lv_font_ui_14.c> +<ui/lv_font_ui_20.c> +<ui/lv_font_ui_28.c>
build_flags =
    ${env.build_flags}
    ; Arduino loop() і події лишаються на ядрі 1 (значення з board-файлу),
    ; протокол сам стає на ядро 0 через xTaskCreatePinnedToCore.
    -DCONFIG_ARDUINO_LOOP_STACK_SIZE=8192
    ; Та сама матриця, що й у тестових скетчах: інверсія не потрібна.
    -DLGFX_INVERT=0
```

---

### touch_debug/esp/src/main_app/main.cpp

```cpp
// Прошивка етапу 3.2: інтерфейс LVGL з трьома вкладками та керування стрес-тестами.
//
// Розподіл задач:
//   ядро 0 - serial (rx/tx протоколу), тут же Arduino loop;
//   ядро 1 - LVGL (lv_timer_handler кожні 5 мс) і watchdog.
//
// Порти: Serial (вбудований USB CDC, USB-OTG) і Serial0 (UART0/CH340, 921600 бод)
//        - протокол на обох одночасно; USBSerial/USBMSC доступні лише в режимі
//        TinyUSB (ARDUINO_USB_MODE=0).

#include <Arduino.h>
#include <esp_task_wdt.h>

#include "AppSerial.hpp"
#include "AppState.hpp"
#include "Display.hpp"
#include "SerialLink.hpp"
#include "Ui.hpp"
#include "UsbStorage.hpp"

#if !ARDUINO_USB_MODE && !ARDUINO_USB_CDC_ON_BOOT
USBCDC USBSerial;
#endif

// WDT керується з UI-задачі, тому заголовок потрібен саме там.

AppState g_state;

void setup()
{
    testPortsBegin(false);

    // USBMSC можливий лише через TinyUSB (ARDUINO_USB_MODE=0). У режимі
    // вбудованого USB Serial/JTAG (USB_MODE=1) канал зайнятий протоколом.
    bool mscReady = false;
#if !ARDUINO_USB_MODE
    mscReady = usbStorage::begin();
#endif

#if !ARDUINO_USB_MODE
    USB.productName("WorkstationControl");
    USB.manufacturerName("Spectre7002");
    USB.begin();
#endif

    logLn("[APP] старт прошивки 0.2.0 (етап 5)");
    if (mscReady)
    {
        logf("[USB] MSC готовий: %lu блоків по %u байт",
             (unsigned long)usbStorage::blockCount(),
             (unsigned)usbStorage::blockSize());
    }
    else
    {
#if ARDUINO_USB_MODE
        logLn("[USB] MSC вимкнено: USB-OTG працює як CDC для протоколу");
#else
        logLn("[USB] УВАГА: не вдалося ініціалізувати FFat/USBMSC");
#endif
    }

    reportPsram("APP");
    logf("[APP] вільна внутрішня RAM: %u байт", (unsigned)ESP.getFreeHeap());

    g_state.begin();

    display::begin();
    if (!display::calibrated())
    {
        logLn("[APP] УВАГА: тач не відкалібрований, координати наближені");
    }

    g_link.begin(&g_state);
    ui::begin();

    // UI живе на ядрі 1, стек із запасом під LVGL і рядкові операції.
    // Watchdog ставиться на саму UI-задачу (див. ui::taskThunk): якщо вона
    // зависне, плата перезавантажиться. Arduino loop лишається без WDT.
    xTaskCreatePinnedToCore(ui::taskThunk, "ui", 10240, nullptr, 4, nullptr, 1);

    logf("[APP] після ініціалізації вільно: внутрішня %u, PSRAM %u",
         (unsigned)ESP.getFreeHeap(), (unsigned)ESP.getFreePsram());
}

void loop()
{
    // Моніторинг памʼяті раз на 10 с - для перевірки відсутності витоків.
    static uint32_t lastReport = 0;
    static uint32_t counter = 0;

    uint32_t now = millis();
    if (now - lastReport >= 10000)
    {
        lastReport = now;
        counter++;

        logf("[MEM] #%lu heap=%u psram=%u rx=%lu tx=%lu drop=%lu",
             (unsigned long)counter,
             (unsigned)ESP.getFreeHeap(),
             (unsigned)ESP.getFreePsram(),
             (unsigned long)g_link.rxCount(),
             (unsigned long)g_link.txCount(),
             (unsigned long)g_link.droppedCount());
    }

    vTaskDelay(pdMS_TO_TICKS(50));
}
```

---

### touch_debug/esp/src/touch_test/main.cpp

```cpp
// Тестовий скетч B (етап 4, п. 5 плану): тач XPT2046 на SPI3_HOST.
//
// Сценарій:
//   1) якщо в NVS є калібрування - завантажити і одразу робочий режим;
//   2) інакше - калібрування по 4 кутах;
//   3) контрольний прохід по 4 кутах з похибкою в пікселях;
//   4) робочий режим: хрестик і координати, довге натискання 3 с у лівому
//      верхньому куті - скидання калібрування.
//
// Написи на екрані - латиницею: вбудований шрифт LovyanGFX містить лише
// ASCII, кирилиця буде на етапі 5 з власним шрифтом. Логи - українською.
//
// Логи йдуть у Serial (USB CDC). У Serial0 (UART0/CH340) - лише один рядок
// на старті та "серце" раз на 5 с.

#include <Arduino.h>
#include <stdio.h>
#include <stdarg.h>
#include <math.h>
#include <LovyanGFX.hpp>
#include "LGFX_Config.hpp"
#include "AppSerial.hpp"
#include "TouchCalibration.hpp"

#if !ARDUINO_USB_MODE && !ARDUINO_USB_CDC_ON_BOOT
USBCDC USBSerial;
#endif

static LGFX lcd;

static constexpr int32_t  TARGET_MARGIN = 26;
static constexpr int32_t  TARGET_SIZE   = 26;
static constexpr uint32_t DEBOUNCE_MS   = 60;
static constexpr uint32_t LONGPRESS_MS  = 3000;
static constexpr uint8_t  SAMPLES       = 5;
// Інтерфейс керується пальцем, тому 25 px достатньо (див. TouchCalibration.hpp).
static constexpr int32_t  MAX_ERR_PX    = 25;
static constexpr int      HEADER_H      = 34;

enum State : uint8_t
{
    ST_CALIBRATE,
    ST_VALIDATE,
    ST_RUN
};

static State s_state = ST_CALIBRATE;
static uint8_t s_target = 0;
static touchcal::RawPoint s_points[touchcal::MAX_POINTS];
static touchcal::Affine   s_affine;
static int32_t s_validateErr[4] = { -1, -1, -1, -1 };

static bool     s_pressed = false;
static uint32_t s_pressStart = 0;
static uint32_t s_releaseAt = 0;
static int32_t  s_rawX = 0;
static int32_t  s_rawY = 0;
static bool     s_needRedraw = true;
static uint32_t s_heartbeat = 0;
static uint32_t s_lastHeartbeat = 0;

struct Corner
{
    int32_t     x;
    int32_t     y;
    const char* name;
};

// Порядок обходу: ЛВ -> ПВ -> ПН -> ЛН.
static Corner cornerAt(uint8_t index)
{
    const int32_t m = TARGET_MARGIN;
    const int32_t w = lcd.width() - m;
    const int32_t h = lcd.height() - m;

    switch (index)
    {
    case 0:  return { m, m, "TOP LEFT" };
    case 1:  return { w, m, "TOP RIGHT" };
    case 2:  return { w, h, "BOTTOM RIGHT" };
    default: return { m, h, "BOTTOM LEFT" };
    }
}

static void printAt(int32_t x, int32_t y, uint8_t size, uint16_t fg, uint16_t bg,
                    const char* fmt, ...)
{
    char buf[80];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);

    lcd.setTextSize(size);
    lcd.setTextColor(fg, bg);
    lcd.setCursor(x, y);
    lcd.print(buf);
}

static void drawCrosshair(int32_t x, int32_t y, uint16_t color, int32_t half)
{
    lcd.drawFastHLine(x - half, y, half * 2, color);
    lcd.drawFastVLine(x, y - half, half * 2, color);
    lcd.drawCircle(x, y, half / 2, color);
}

static void drawTarget(uint8_t index, const char* hint)
{
    const Corner c = cornerAt(index);

    lcd.fillScreen(TFT_BLACK);
    lcd.fillRect(0, 0, lcd.width(), HEADER_H, TFT_NAVY);
    printAt(8, 8, 2, TFT_WHITE, TFT_NAVY, "%s", hint);

    printAt(8, HEADER_H + 10, 1, TFT_WHITE, TFT_BLACK,
            "Point %u of 4: %s", (unsigned)(index + 1), c.name);
    printAt(8, HEADER_H + 28, 1, TFT_LIGHTGREY, TFT_BLACK,
            "Touch the center of the cross and release");

    drawCrosshair(c.x, c.y, TFT_GREEN, TARGET_SIZE);
    lcd.drawRect(c.x - TARGET_SIZE, c.y - TARGET_SIZE,
                 TARGET_SIZE * 2, TARGET_SIZE * 2, TFT_GREEN);

    logf("[TOUCH] target=%u corner=%s screen=(%ld,%ld)",
         (unsigned)(index + 1), c.name, (long)c.x, (long)c.y);
}

static void drawMessage(const char* title, uint16_t titleColor,
                        const char* line1, const char* line2)
{
    lcd.fillScreen(TFT_BLACK);
    printAt(8, 40, 2, titleColor, TFT_BLACK, "%s", title);
    printAt(8, 84, 1, TFT_WHITE, TFT_BLACK, "%s", line1);
    printAt(8, 100, 1, TFT_WHITE, TFT_BLACK, "%s", line2);
}

static void drawGrid()
{
    lcd.fillScreen(TFT_BLACK);
    lcd.fillRect(0, 0, lcd.width(), HEADER_H, TFT_NAVY);
    printAt(8, 8, 2, TFT_WHITE, TFT_NAVY, "TOUCH: RUN MODE");

    printAt(8, HEADER_H + 8, 1, TFT_WHITE, TFT_BLACK,
            "Touch the screen. Long press 3 s in the top left");
    printAt(8, HEADER_H + 24, 1, TFT_WHITE, TFT_BLACK,
            "corner to clear the saved calibration.");

    const int32_t left   = 10;
    const int32_t top    = HEADER_H + 44;
    const int32_t right  = lcd.width() - 10;
    const int32_t bottom = lcd.height() - 44;
    const int32_t w      = right - left;
    const int32_t h      = bottom - top;

    lcd.drawRect(left, top, w, h, TFT_DARKGREY);
    for (int i = 1; i < 8; ++i)
    {
        lcd.drawFastVLine(left + w * i / 8, top, h, TFT_DARKGREY);
    }
    for (int i = 1; i < 5; ++i)
    {
        lcd.drawFastHLine(left, top + h * i / 5, w, TFT_DARKGREY);
    }
}

static void redrawState()
{
    switch (s_state)
    {
    case ST_CALIBRATE:
        drawTarget(s_target, "CALIBRATION");
        break;
    case ST_VALIDATE:
        drawTarget(s_target, "CHECK PASS");
        break;
    case ST_RUN:
        drawGrid();
        break;
    }
    s_needRedraw = false;
}

// Читає сирі координати тача та усереднює кілька відліків.
// Використовується документована сигнатура з lgfx::touch_point_t,
// щоб не залежати від перевантажень getTouchRaw(int32_t*, int32_t*).
// Повертає true і середні значення, якщо палець на екрані.
static bool readStableRaw(int32_t* outX, int32_t* outY)
{
    int32_t sx = 0;
    int32_t sy = 0;
    uint8_t got = 0;

    for (uint8_t i = 0; i < SAMPLES; ++i)
    {
        lgfx::touch_point_t tp;
        memset(&tp, 0, sizeof(tp));
        if (lcd.getTouchRaw(&tp, 1))
        {
            sx += tp.x;
            sy += tp.y;
            ++got;
        }
        delay(4);
    }

    if (got == 0)
    {
        return false;
    }

    *outX = sx / got;
    *outY = sy / got;
    return true;
}

static void handleCalibrationPoint(int32_t rawX, int32_t rawY)
{
    if (s_target >= touchcal::MAX_POINTS)
    {
        // Захист від повторного входу після невдалої підгонки.
        s_target = 0;
    }

    const Corner c = cornerAt(s_target);

    s_points[s_target].rawX    = rawX;
    s_points[s_target].rawY    = rawY;
    s_points[s_target].screenX = c.x;
    s_points[s_target].screenY = c.y;

    logf("[TOUCH] point %u: raw=(%ld,%ld) -> screen=(%ld,%ld)",
         (unsigned)(s_target + 1), (long)rawX, (long)rawY, (long)c.x, (long)c.y);

    ++s_target;
    if (s_target < touchcal::MAX_POINTS)
    {
        drawTarget(s_target, "CALIBRATION");
        return;
    }

    touchcal::Affine fit;
    if (!touchcal::fit(s_points, touchcal::MAX_POINTS, &fit))
    {
        drawMessage("CALIBRATION FAILED", TFT_ORANGE,
                    "Degenerate points (all taps in one place).",
                    "Restarting calibration in 3 s.");
        logLn("[TOUCH] fit failed: degenerate points");
        delay(3000);
        s_state = ST_CALIBRATE;
        s_target = 0;
        drawTarget(0, "CALIBRATION");
        s_needRedraw = false;
        return;
    }

    s_affine = fit;
    bool saved = touchcal::save(s_affine, s_points, touchcal::MAX_POINTS);

    logf("[TOUCH] fit: a=%.6f b=%.6f c=%.2f d=%.6f e=%.6f f=%.2f",
         s_affine.a, s_affine.b, s_affine.c, s_affine.d, s_affine.e, s_affine.f);
    logf("[TOUCH] saved to NVS: %s", saved ? "ok" : "FAIL");

    s_state = ST_VALIDATE;
    s_target = 0;
    s_validateErr[0] = s_validateErr[1] = -1;
    s_validateErr[2] = s_validateErr[3] = -1;
    drawTarget(s_target, "CHECK PASS");
}

static void handleValidationPoint(int32_t rawX, int32_t rawY)
{
    const Corner c = cornerAt(s_target);
    int32_t sx = 0;
    int32_t sy = 0;
    s_affine.mapRaw(rawX, rawY, &sx, &sy);

    const int32_t dx = sx - c.x;
    const int32_t dy = sy - c.y;
    const int32_t err = (int32_t)sqrtf((float)(dx * dx + dy * dy));
    s_validateErr[s_target] = err;

    logf("[TOUCH] check %u: raw=(%ld,%ld) mapped=(%ld,%ld) target=(%ld,%ld) err=%ldpx",
         (unsigned)(s_target + 1), (long)rawX, (long)rawY,
         (long)sx, (long)sy, (long)c.x, (long)c.y, (long)err);

    ++s_target;
    if (s_target < 4)
    {
        drawTarget(s_target, "CHECK PASS");
        return;
    }

    int32_t worst = 0;
    for (int i = 0; i < 4; ++i)
    {
        if (s_validateErr[i] > worst)
        {
            worst = s_validateErr[i];
        }
    }

    logf("[TOUCH] worst=%ldpx (target <= %ldpx)",
         (long)worst, (long)MAX_ERR_PX);

    char line1[64];
    char line2[64];
    snprintf(line1, sizeof(line1), "Worst error: %ld px (target <= %ld px).",
             (long)worst, (long)MAX_ERR_PX);
    snprintf(line2, sizeof(line2), "Calibration saved to NVS.");

    drawMessage(worst <= MAX_ERR_PX ? "CALIBRATION OK" : "ERROR TOO LARGE",
                worst <= MAX_ERR_PX ? TFT_GREEN : TFT_ORANGE,
                line1, line2);

    if (worst > MAX_ERR_PX)
    {
        printAt(8, 140, 1, TFT_YELLOW, TFT_BLACK,
                "Restarting calibration in 3 s.");
        delay(3000);
        s_state = ST_CALIBRATE;
        s_target = 0;
        drawTarget(0, "CALIBRATION");
        s_needRedraw = false;
        return;
    }

    delay(1800);
    s_state = ST_RUN;
    s_needRedraw = true;
}

static void handleRunState()
{
    int32_t sx = 0;
    int32_t sy = 0;
    s_affine.mapRaw(s_rawX, s_rawY, &sx, &sy);

    lcd.fillRect(0, lcd.height() - 40, lcd.width(), 40, TFT_BLACK);
    printAt(8, lcd.height() - 34, 2, TFT_GREEN, TFT_BLACK, "x=%ld  y=%ld",
            (long)sx, (long)sy);

    int32_t cx = (sx < 0) ? 0 : (sx > lcd.width() - 1 ? lcd.width() - 1 : sx);
    int32_t cy = (sy < 0) ? 0 : (sy > lcd.height() - 1 ? lcd.height() - 1 : sy);
    drawCrosshair(cx, cy, TFT_YELLOW, 10);

    logf("[TOUCH] screen=(%ld,%ld)", (long)sx, (long)sy);
}

static void resetCalibration()
{
    touchcal::clear();
    memset(s_points, 0, sizeof(s_points));
    s_affine = touchcal::Affine();
    s_state = ST_CALIBRATE;
    s_target = 0;
    s_needRedraw = true;
    logLn("[TOUCH] calibration cleared, restarting 4-corner calibration");
}

void setup()
{
    testPortsBegin();
    logLn("[TOUCH] старт тесту тача XPT2046");
    reportPsram("TOUCH");

    lcd.init();
    lcd.setRotation(LGFX_ROTATION);
    lcd.setBrightness(255);

    logf("[TOUCH] panel=%dx%d", lcd.width(), lcd.height());
    protoProbe("touch_test");

    if (touchcal::load(&s_affine))
    {
        logf("[TOUCH] loaded from NVS: a=%.6f b=%.6f c=%.2f d=%.6f e=%.6f f=%.2f",
             s_affine.a, s_affine.b, s_affine.c, s_affine.d, s_affine.e, s_affine.f);
        s_state = ST_RUN;
    }
    else
    {
        logLn("[TOUCH] no saved calibration, starting 4-corner calibration");
        s_state = ST_CALIBRATE;
        s_target = 0;
    }

    s_needRedraw = true;
}

void loop()
{
    const uint32_t now = millis();

    if (now - s_lastHeartbeat >= 5000)
    {
        s_lastHeartbeat = now;
        protoHeartbeat(++s_heartbeat);
    }

    if (s_needRedraw)
    {
        redrawState();
    }

    int32_t rawX = 0;
    int32_t rawY = 0;
    const bool pressed = readStableRaw(&rawX, &rawY);

    if (pressed)
    {
        s_rawX = rawX;
        s_rawY = rawY;
    }

    // Фронт натискання.
    if (pressed && !s_pressed)
    {
        s_pressed = true;
        s_pressStart = now;

        if (now - s_releaseAt < DEBOUNCE_MS)
        {
            return; // брязкіт одразу після відпускання
        }

        logf("[TOUCH] down raw=(%ld,%ld)", (long)rawX, (long)rawY);

        if (s_state == ST_CALIBRATE)
        {
            handleCalibrationPoint(rawX, rawY);
        }
        else if (s_state == ST_VALIDATE)
        {
            handleValidationPoint(rawX, rawY);
        }
        return;
    }

    // Утримання.
    if (pressed && s_pressed)
    {
        if (s_state == ST_RUN)
        {
            const bool longEnough = (now - s_pressStart) >= LONGPRESS_MS;
            if (longEnough)
            {
                int32_t sx = 0;
                int32_t sy = 0;
                s_affine.mapRaw(s_rawX, s_rawY, &sx, &sy);
                if (sx < 90 && sy < 90)
                {
                    resetCalibration();
                    s_pressed = false;
                    s_releaseAt = now;
                    return;
                }
                s_pressStart = now; // скидання не повторюємо
            }
            handleRunState();
        }
        return;
    }

    // Фронт відпускання.
    if (!pressed && s_pressed)
    {
        s_pressed = false;
        s_releaseAt = now;
        logLn("[TOUCH] up");

        if (s_state == ST_RUN)
        {
            lcd.fillRect(0, lcd.height() - 40, lcd.width(), 40, TFT_BLACK);
            printAt(8, lcd.height() - 30, 1, TFT_DARKGREY, TFT_BLACK,
                    "waiting for touch...");
        }
        return;
    }
}
```

---

### touch_debug/esp/src/display_test/main.cpp

```cpp
// Тестовий скетч A (етап 4, п. 4 плану): перевірка дисплея ILI9488 480x320.
//
// Що перевіряється:
//   1) заливка чистими кольорами R/G/B/білим/чорним - порядок кольорів і інверсія;
//   2) смуги кольорів і сірий градієнт;
//   3) перемикання інверсії на льоту, щоб обрати правильний cfg.invert;
//   4) бенчмарк fps повної заливки екрана.
//
// Написи на екрані - латиницею: вбудований шрифт LovyanGFX містить лише
// ASCII. Кирилиця буде на етапі 5 з власним шрифтом. Логи - українською.
//
// Логи йдуть у Serial (нативний USB CDC), у Serial0 (UART0, CH340) - один
// службовий рядок на старті та "серце" раз на 5 с, щоб перевірити порт.

#include <Arduino.h>
#include <stdio.h>
#include <stdarg.h>
#include <LovyanGFX.hpp>
#include "LGFX_Config.hpp"
#include "AppSerial.hpp"

#if !ARDUINO_USB_MODE && !ARDUINO_USB_CDC_ON_BOOT
USBCDC USBSerial;
#endif

static LGFX lcd;

static constexpr uint32_t STEP_MS     = 1800; // тривалість кроку демо
static constexpr uint32_t BENCH_FILLS = 60;   // заливок у бенчмарку
static constexpr int      HEADER_H    = 34;

enum DemoStep : uint8_t
{
    STEP_RED = 0,
    STEP_GREEN,
    STEP_BLUE,
    STEP_WHITE,
    STEP_BLACK,
    STEP_BARS,
    STEP_GRAY,
    STEP_INVERT,
    STEP_DONE
};

static DemoStep s_step = STEP_RED;
static uint32_t s_stepStart = 0;
static bool     s_invertOn = false;
static uint32_t s_heartbeat = 0;
static uint32_t s_lastHeartbeat = 0;
static uint32_t s_benchCount = 0;
static uint32_t s_benchStartMs = 0;
static float    s_lastFps = 0.0f;
static bool     s_benchDone = false;
static uint32_t s_benchDoneAt = 0;
static uint32_t s_benchElapsed = 0;

// LovyanGFX має власний printf з обмеженим набором специфікаторів,
// тому форматуємо через vsnprintf і друкуємо готовий рядок.
static void printAt(int32_t x, int32_t y, uint8_t size, uint16_t fg, uint16_t bg,
                    const char* fmt, ...)
{
    char buf[80];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);

    lcd.setTextSize(size);
    lcd.setTextColor(fg, bg);
    lcd.setCursor(x, y);
    lcd.print(buf);
}

static void drawHeader(const char* title, uint16_t fg, uint16_t bg)
{
    lcd.fillRect(0, 0, lcd.width(), HEADER_H, bg);
    printAt(8, 6, 2, fg, bg, "%s", title);
}

static void drawColorStep(const char* name, uint16_t color, uint16_t textColor, const char* note)
{
    lcd.fillScreen(color);
    drawHeader(name, textColor, color);
    printAt(8, 50, 2, textColor, color, "480x320 %s", name);
    printAt(8, 84, 1, textColor, color, "%s", note);
    logf("[DISPLAY] step=%s color=0x%04X", name, color);
}

static void drawColorBars()
{
    const uint16_t bars[8] = {
        lcd.color565(255, 0, 0),     lcd.color565(0, 255, 0),
        lcd.color565(0, 0, 255),     lcd.color565(255, 255, 0),
        lcd.color565(0, 255, 255),   lcd.color565(255, 0, 255),
        lcd.color565(255, 255, 255), lcd.color565(0, 0, 0)
    };
    const char* names[8] = { "R", "G", "B", "Y", "C", "M", "W", "K" };

    const int barW = lcd.width() / 8;
    lcd.fillScreen(TFT_BLACK);
    for (int i = 0; i < 8; ++i)
    {
        lcd.fillRect(i * barW, HEADER_H + 6, barW, lcd.height() - HEADER_H - 40, bars[i]);
        uint16_t fg = (i == 6) ? TFT_BLACK : TFT_WHITE;
        printAt(i * barW + barW / 2 - 6, lcd.height() / 2 - 8, 2, fg, bars[i], "%s", names[i]);
    }

    drawHeader("COLOR BARS", TFT_WHITE, TFT_BLACK);
    printAt(8, lcd.height() - 24, 1, TFT_WHITE, TFT_BLACK,
            "Expect R G B Y C M W K from left; red first");
    logLn("[DISPLAY] step=COLOR_BARS");
}

static void drawGrayGradient()
{
    lcd.fillScreen(TFT_BLACK);
    drawHeader("GRAY 0..255", TFT_WHITE, TFT_BLACK);

    const int32_t top = HEADER_H + 6;
    const int32_t h = lcd.height() - top - 36;

    lcd.startWrite();
    for (int32_t x = 0; x < lcd.width(); ++x)
    {
        uint8_t v = (uint8_t)((x * 255) / (lcd.width() - 1));
        lcd.drawFastVLine(x, top, h, lcd.color565(v, v, v));
    }
    lcd.endWrite();

    printAt(8, lcd.height() - 24, 1, TFT_WHITE, TFT_BLACK,
            "Gradient must be smooth and neutral (no color cast)");
    logLn("[DISPLAY] step=GRAY_GRADIENT");
}

static void drawInvertStep()
{
    const uint16_t bg = s_invertOn ? TFT_WHITE : TFT_BLACK;
    const uint16_t fg = s_invertOn ? TFT_BLACK : TFT_WHITE;

    lcd.fillScreen(bg);
    drawHeader(s_invertOn ? "INVERT ON" : "INVERT OFF", fg, bg);
    printAt(8, 50, 2, fg, bg, "Background must be %s", s_invertOn ? "WHITE" : "BLACK");
    printAt(8, 86, 1, fg, bg, "If earlier steps had inverted colors, set");
    printAt(8, 102, 1, fg, bg, "cfg.invert = true in LGFX_Config.hpp");
    printAt(8, 126, 1, fg, bg, "Invert is toggled on, then off, then benchmark.");
    logf("[DISPLAY] step=INVERT invert=%d", s_invertOn ? 1 : 0);
}

// Бенчмарк: повна заливка екрана кольорами, що змінюються.
// ILI9488 працює по SPI в 18-бітному режимі (3 байти на піксель):
// 480*320*3 = 460800 байт на кадр, орієнтир на 40 МГц - близько 8..12 fps.
static void benchTick()
{
    if (s_benchDone)
    {
        if (millis() - s_benchDoneAt < 4000)
        {
            return;
        }

        // Показати результат ще раз і повернутись до демо кольорів.
        lcd.fillScreen(TFT_BLACK);
        drawHeader("FPS BENCHMARK", TFT_WHITE, TFT_BLACK);
        printAt(8, 46, 4, TFT_GREEN, TFT_BLACK, "%d.%d fps",
                (int)s_lastFps, (int)((s_lastFps - (int)s_lastFps) * 10));
        printAt(8, 96, 1, TFT_WHITE, TFT_BLACK, "%lu fills, %lu ms total",
                (unsigned long)BENCH_FILLS, (unsigned long)s_benchElapsed);
        printAt(8, 112, 1, TFT_WHITE, TFT_BLACK, "write freq %d MHz, 18-bit SPI",
                (int)(LGFX_FREQ_WRITE / 1000000));
        printAt(8, 140, 1, TFT_YELLOW, TFT_BLACK,
                "Artifacts? Rebuild with -DLGFX_FREQ_WRITE=27000000");

        s_benchDone = false;
        s_benchCount = 0;
        s_step = STEP_RED;
        s_stepStart = millis();
        return;
    }

    if (s_benchCount == 0)
    {
        s_benchStartMs = millis();
    }

    const uint16_t colors[4] = { TFT_RED, TFT_GREEN, TFT_BLUE, TFT_WHITE };
    lcd.fillScreen(colors[s_benchCount & 3]);
    ++s_benchCount;

    if (s_benchCount < BENCH_FILLS)
    {
        return;
    }

    uint32_t elapsed = millis() - s_benchStartMs;
    s_lastFps = (elapsed == 0) ? 0.0f : ((float)BENCH_FILLS * 1000.0f) / (float)elapsed;
    logf("[DISPLAY] benchmark fps=%.2f fills=%lu ms=%lu",
         s_lastFps, (unsigned long)BENCH_FILLS, (unsigned long)elapsed);

    s_benchDone = true;
    s_benchDoneAt = millis();
    s_benchElapsed = elapsed;
}

void setup()
{
    testPortsBegin();
    logLn("[DISPLAY] старт тесту дисплея ILI9488 480x320");
    reportPsram("DISPLAY");

    lcd.init();
    lcd.setRotation(LGFX_ROTATION);
    lcd.setBrightness(255);

    logf("[DISPLAY] panel=%dx%d rotation=%d freq_write=%d",
         lcd.width(), lcd.height(), (int)LGFX_ROTATION, (int)LGFX_FREQ_WRITE);

    if (lcd.width() != 480 || lcd.height() != 320)
    {
        logLn("[DISPLAY] УВАГА: очікувалось 480x320, перевірте LGFX_ROTATION");
    }

    protoProbe("display_test");
    s_step = STEP_RED;
    s_stepStart = millis();
}

void loop()
{
    uint32_t now = millis();

    // "Серце" в протокольний порт: перевірка UART0/CH340, не заважає логам.
    if (now - s_lastHeartbeat >= 5000)
    {
        s_lastHeartbeat = now;
        protoHeartbeat(++s_heartbeat);
    }

    if (s_step == STEP_DONE)
    {
        benchTick();
        return;
    }

    if (now - s_stepStart < STEP_MS)
    {
        return;
    }

    s_stepStart = now;

    switch (s_step)
    {
    case STEP_RED:
        drawColorStep("RED", lcd.color565(255, 0, 0), TFT_WHITE,
                      "Must be saturated red, not blue or green");
        break;
    case STEP_GREEN:
        drawColorStep("GREEN", lcd.color565(0, 255, 0), TFT_BLACK,
                      "Must be pure green, no yellow cast");
        break;
    case STEP_BLUE:
        drawColorStep("BLUE", lcd.color565(0, 0, 255), TFT_WHITE,
                      "Must be pure blue");
        break;
    case STEP_WHITE:
        drawColorStep("WHITE", TFT_WHITE, TFT_BLACK,
                      "Uniform white, no pink/yellow patches");
        break;
    case STEP_BLACK:
        drawColorStep("BLACK", TFT_BLACK, TFT_WHITE,
                      "Must be black; if white, set cfg.invert = true");
        break;
    case STEP_BARS:
        drawColorBars();
        break;
    case STEP_GRAY:
        drawGrayGradient();
        break;
    case STEP_INVERT:
        s_invertOn = !s_invertOn;
        lcd.invertDisplay(s_invertOn);
        drawInvertStep();
        if (!s_invertOn)
        {
            // Повертаємо інверсію у вихідний стан і завершуємо демо.
            lcd.invertDisplay(false);
            s_step = STEP_DONE;
            s_benchCount = 0;
            s_benchDone = false;
        }
        return;
    default:
        s_step = STEP_DONE;
        return;
    }

    s_step = (DemoStep)((uint8_t)s_step + 1);
}
```

