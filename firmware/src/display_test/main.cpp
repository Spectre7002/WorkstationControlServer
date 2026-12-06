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
