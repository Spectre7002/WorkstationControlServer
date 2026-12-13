#include "Display.hpp"

#include "LGFX_Config.hpp"
#include "AppSerial.hpp"
#include "TouchCalibration.hpp"

namespace display {

namespace {

LGFX s_lcd;
touchcal::Affine s_affine;

// Аварійне перетворення, якщо в NVS немає калібрування:
// XPT2046 віддає 0..4095 у нативній орієнтації панелі 320x480.
void rawToScreen(int32_t rawX, int32_t rawY, int32_t* outX, int32_t* outY)
{
    int32_t w = s_lcd.width();
    int32_t h = s_lcd.height();
    int32_t x;
    int32_t y;

    // Звичайний if, а не #if: LGFX_ROTATION - constexpr, препроцесор її не бачить
    // і завжди взяв би вітку #else.
    if (LGFX_ROTATION & 1)
    {
        // Альбомна орієнтація (480x320): осі X та Y тача поміняні місцями відносно екрана.
        x = (int32_t)((int64_t)rawY * (w - 1) / 4095);
        y = (int32_t)((int64_t)rawX * (h - 1) / 4095);
    }
    else
    {
        x = (int32_t)((int64_t)rawX * (w - 1) / 4095);
        y = (int32_t)((int64_t)(4095 - rawY) * (h - 1) / 4095);
    }

    if (x < 0) x = 0;
    if (x > w - 1) x = w - 1;
    if (y < 0) y = 0;
    if (y > h - 1) y = h - 1;

    *outX = x;
    *outY = y;
}

// Діагностика відсіяних серій, не частіше 1 разу на секунду.
void logTouchDiag(const char* reason, uint8_t got, int32_t rawX, int32_t rawY)
{
    static uint32_t s_lastLogMs = 0;
    uint32_t now = millis();
    if (now - s_lastLogMs < 1000)
    {
        return;
    }
    s_lastLogMs = now;
    logf("[TOUCH_DIAG] %s: got=%u/5 rawX=%ld rawY=%ld",
         reason, (unsigned)got, (long)rawX, (long)rawY);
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
    // 5 відліків + медіана: перший кадр торкання XPT2046 дає викид АЦП,
    // через який LVGL не фіксував клік по віджету.
    constexpr uint8_t SAMPLES = 5;
    int32_t xs[SAMPLES];
    int32_t ys[SAMPLES];
    uint8_t got = 0;

    for (uint8_t i = 0; i < SAMPLES; ++i)
    {
        lgfx::touch_point_t tp;
        memset(&tp, 0, sizeof(tp));

        if (s_lcd.getTouchRaw(&tp, 1) > 0)
        {
            xs[got] = tp.x;
            ys[got] = tp.y;
            ++got;
        }

        if (i + 1 < SAMPLES)
        {
            delayMicroseconds(300);
        }
    }

    // Нестабільний контакт або слабке натискання (1..2 відліки з 5).
    if (got > 0 && got < 3)
    {
        logTouchDiag("слабкий/нестабільний сигнал", got, xs[0], ys[0]);
        return false;
    }

    if (got == 0)
    {
        return false;
    }

    for (uint8_t i = 1; i < got; ++i)
    {
        int32_t kx = xs[i];
        int32_t ky = ys[i];
        int8_t j = (int8_t)i - 1;
        while (j >= 0 && xs[j] > kx)
        {
            xs[j + 1] = xs[j];
            --j;
        }
        xs[j + 1] = kx;

        j = (int8_t)i - 1;
        while (j >= 0 && ys[j] > ky)
        {
            ys[j + 1] = ys[j];
            --j;
        }
        ys[j + 1] = ky;
    }

    int32_t rawX = xs[got / 2];
    int32_t rawY = ys[got / 2];

    // При відриві пальця відліки хаотичні, і медіана «стрибає» в кут екрана.
    // Таку серію ігноруємо: LVGL відпустить палець на останній нормальній
    // координаті, тому LV_EVENT_CLICKED не смикається.
    if (xs[got - 1] - xs[0] > LGFX_TOUCH_MAX_SPREAD ||
        ys[got - 1] - ys[0] > LGFX_TOUCH_MAX_SPREAD)
    {
        logTouchDiag("розкид серії (фантом при відриві)", got, rawX, rawY);
        return false;
    }

    if (s_affine.valid)
    {
        int32_t sx = 0;
        int32_t sy = 0;
        s_affine.mapRaw(rawX, rawY, &sx, &sy);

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

    rawToScreen(rawX, rawY, x, y);
    return true;
}

bool calibrated()
{
    return s_affine.valid;
}

} // namespace display
