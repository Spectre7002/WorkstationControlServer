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
