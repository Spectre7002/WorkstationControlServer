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

// У LovyanGFX немає cfg.thresh для XPT2046 (ITouch::config_t має лише
// freq/x_min/x_max/y_min/y_max/pin_*), а getTouchRaw() не фільтрує силу
// натискання - при відриві пальця він віддає «фантомну» координату в кут
// (напр. x=479 y=30), і LVGL скасовує LV_EVENT_CLICKED. Тому відсів робимо
// самі: серія з 5 відліків приймається лише якщо її розкид по x і y не
// більший за цей допуск (сирі одиниці 0..4095; справжній палець дає одиниці,
// відрив - сотні й тисячі).
static constexpr int32_t LGFX_TOUCH_MAX_SPREAD = 150;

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
