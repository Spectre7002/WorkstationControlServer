#include "Ui.hpp"

#include <Arduino.h>
#include <esp_heap_caps.h>
#include <esp_task_wdt.h>
#include <lvgl.h>
#include <stdio.h>
#include <string.h>

#include "AppSerial.hpp"
#include "AppState.hpp"
#include "Display.hpp"
#include "SerialLink.hpp"

// Шрифти оголошені через LV_FONT_CUSTOM_DECLARE у lv_conf.h,
// тому тут достатньо extern "C"-оголошень без повторного LV_FONT_DECLARE.
extern "C" {
extern const lv_font_t lv_font_ui_14;
extern const lv_font_t lv_font_ui_20;
extern const lv_font_t lv_font_ui_28;
}

namespace ui {

namespace {

// ---------- геометрія ----------
static constexpr int32_t SCREEN_W = 480;
static constexpr int32_t SCREEN_H = 320;
static constexpr int32_t STATUS_H = 34;
static constexpr int32_t TABS_H = 52;
static constexpr int32_t CONTENT_Y = STATUS_H;
static constexpr int32_t CONTENT_H = SCREEN_H - STATUS_H - TABS_H;

// ---------- кольори ----------
static constexpr uint32_t COL_BG = 0x101418;
static constexpr uint32_t COL_PANEL = 0x1B2229;
static constexpr uint32_t COL_PANEL_HI = 0x232C35;
static constexpr uint32_t COL_TEXT = 0xE8EEF4;
static constexpr uint32_t COL_TEXT_DIM = 0x8A97A4;
static constexpr uint32_t COL_ACCENT = 0x2E9BF0;
static constexpr uint32_t COL_OK = 0x37B24D;
static constexpr uint32_t COL_WARN = 0xF08C00;
static constexpr uint32_t COL_DANGER = 0xD6336C;

// Кольори температури за нагрівом (вимога етапу 6.1).
static constexpr uint32_t COL_TEMP_OK = 0x4ADE80;    // < 65 °C
static constexpr uint32_t COL_TEMP_WARN = 0xFACC15;  // 65..82 °C
static constexpr uint32_t COL_TEMP_CRIT = 0xF87171;  // >= порога компонента

static constexpr int CPU_TEMP_CRIT = 83;
static constexpr int GPU_TEMP_CRIT = 80;

// Колір за нагрівом. Викликається лише з appendTemp, яка сама
// відсіює випадок "датчика немає", тому нуль тут не обробляється.
static uint32_t tempColor(int tempCelsius, int critThreshold)
{
    if (tempCelsius >= critThreshold)
    {
        return COL_TEMP_CRIT;
    }

    if (tempCelsius >= 65)
    {
        return COL_TEMP_WARN;
    }

    return COL_TEMP_OK;
}

// snprintf повертає потрібну довжину навіть тоді, коли рядок обрізано.
// Без затискання наступний запис вийшов би за межі буфера.
static int clampPos(int pos, size_t size)
{
    if (size == 0)
    {
        return 0;
    }

    if (pos < 0)
    {
        return 0;
    }

    return ((size_t)pos < size) ? pos : (int)(size - 1);
}

// Дописує у рядок фрагмент з температурою, пофарбований ТІЛЬКИ він:
// LVGL 8.3 розуміє "#RRGGBB текст#" і фарбує лише цей відрізок.
// Раніше колір ставився на весь label, і разом з температурою зеленіли
// відсоток завантаження та вати, а при відсутньому датчику вся строка,
// включно з валідними %, ставала сірою. Тут цього немає.
//
// temp <= 0 (датчика немає) дає нейтральний "--°C" без маркерів кольору,
// щоб решта рядка зберегла звичайний колір тексту.
static int appendTemp(char* text, size_t size, int pos, int temp, int critThreshold)
{
    if (text == nullptr || size == 0 || pos < 0 || (size_t)pos >= size)
    {
        return pos;
    }

    size_t room = size - (size_t)pos;
    int written;

    if (temp <= 0)
    {
        written = snprintf(text + pos, room, "  --°C");
    }
    else
    {
        written = snprintf(text + pos, room, "  #%06X %d°C#",
                           (unsigned)tempColor(temp, critThreshold), temp);
    }

    if (written < 0)
    {
        return pos;
    }

    return clampPos(pos + written, size);
}

enum Screen : uint8_t
{
    SCR_MONITOR = 0,
    SCR_TESTS,
    SCR_SESSION,
    SCR_COUNT
};

static const char* PAGE_NAMES[SCR_COUNT] = { "dashboard", "stress", "session" };
static const char* TAB_TITLES[SCR_COUNT] = { "МОНІТОР", "ТЕСТИ", "СЕСІЯ" };

// ---------- LVGL буфери ----------
static lv_disp_draw_buf_t s_drawBuf;
static lv_color_t* s_buf1 = nullptr;
static lv_color_t* s_buf2 = nullptr;
static lv_disp_drv_t s_dispDrv;
static lv_indev_drv_t s_indevDrv;

// ---------- віджети ----------
static lv_obj_t* s_root = nullptr;
static lv_obj_t* s_statusPc = nullptr;
static lv_obj_t* s_statusLink = nullptr;
static lv_obj_t* s_tabBtn[SCR_COUNT] = { nullptr };
static lv_obj_t* s_screen[SCR_COUNT] = { nullptr };
static lv_obj_t* s_offlineOverlay = nullptr;

// Dashboard
static lv_obj_t* s_cpuBar = nullptr;
static lv_obj_t* s_gpuBar = nullptr;
static lv_obj_t* s_ramBar = nullptr;
static lv_obj_t* s_cpuLabel = nullptr;
static lv_obj_t* s_gpuLabel = nullptr;
static lv_obj_t* s_ramLabel = nullptr;
static lv_obj_t* s_netLabel = nullptr;
static lv_obj_t* s_netSpeed = nullptr;

// Tests
static lv_obj_t* s_stressButtons[5] = { nullptr };

// Session
static lv_obj_t* s_sessionTime = nullptr;
static lv_obj_t* s_sessionMaxCpu = nullptr;
static lv_obj_t* s_sessionMaxGpu = nullptr;
static lv_obj_t* s_sessionAvgCpu = nullptr;

// Fullscreen temperature chart
static lv_obj_t* s_fullscreenChartScreen = nullptr;
static lv_obj_t* s_fullscreenChart = nullptr;
static lv_obj_t* s_fullscreenChartTitle = nullptr;
static lv_chart_series_t* s_fullscreenChartSeries = nullptr;
static bool s_fullscreenChartMode = false;
static bool s_fullscreenChartCpu = true;

static Screen s_active = SCR_MONITOR;
static uint32_t s_lastRefresh = 0;
static AppSnapshot s_snap;

// ---------- допоміжні ----------
static void stylePanel(lv_obj_t* obj)
{
    lv_obj_set_style_bg_color(obj, lv_color_hex(COL_PANEL), 0);
    lv_obj_set_style_bg_opa(obj, LV_OPA_COVER, 0);
    lv_obj_set_style_border_width(obj, 0, 0);
    lv_obj_set_style_radius(obj, 10, 0);
    lv_obj_set_style_pad_all(obj, 8, 0);
    lv_obj_clear_flag(obj, LV_OBJ_FLAG_SCROLLABLE);
}

// lv_label_set_text завжди перемальовує напис, навіть якщо текст той самий.
// Для періодичних оновлень порівнюємо самостійно й пропускаємо зайву роботу.
static void setLabelIfChanged(lv_obj_t* label, const char* text)
{
    if (label == nullptr || text == nullptr)
    {
        return;
    }

    const char* current = lv_label_get_text(label);
    if (current != nullptr && strcmp(current, text) == 0)
    {
        return;
    }

    lv_label_set_text(label, text);
}

static lv_obj_t* makeLabel(lv_obj_t* parent, const lv_font_t* font, uint32_t color)
{
    lv_obj_t* label = lv_label_create(parent);
    lv_obj_set_style_text_font(label, font, 0);
    lv_obj_set_style_text_color(label, lv_color_hex(color), 0);
    lv_label_set_text(label, "");
    return label;
}

// Кнопка під палець: висота 56-64, шрифт 20.
static lv_obj_t* makeButton(lv_obj_t* parent, const char* text, const lv_font_t* font,
                            uint32_t bg, int32_t h)
{
    lv_obj_t* btn = lv_btn_create(parent);
    lv_obj_set_height(btn, h);
    lv_obj_set_style_bg_color(btn, lv_color_hex(bg), 0);
    lv_obj_set_style_bg_color(btn, lv_color_hex(COL_PANEL_HI), LV_STATE_PRESSED);
    lv_obj_set_style_radius(btn, 10, 0);
    lv_obj_set_style_shadow_width(btn, 0, 0);
    lv_obj_set_style_border_width(btn, 0, 0);
    lv_obj_set_style_pad_all(btn, 4, 0);

    lv_obj_t* label = lv_label_create(btn);
    lv_obj_set_style_text_font(label, font, 0);
    lv_obj_set_style_text_color(label, lv_color_hex(COL_TEXT), 0);
    lv_label_set_text(label, text);
    lv_obj_center(label);

    return btn;
}

static void styleBar(lv_obj_t* bar, uint32_t color)
{
    lv_obj_set_height(bar, 22);
    lv_bar_set_range(bar, 0, 100);
    lv_obj_set_style_bg_color(bar, lv_color_hex(COL_PANEL_HI), LV_PART_MAIN);
    lv_obj_set_style_radius(bar, 11, LV_PART_MAIN);
    lv_obj_set_style_bg_color(bar, lv_color_hex(color), LV_PART_INDICATOR);
    lv_obj_set_style_radius(bar, 11, LV_PART_INDICATOR);
}

// ---------- події ----------
static void refreshDashboard();
static void refreshTests();
static void refreshSession();
static void openFullscreenChart(bool cpu);
static void refreshFullscreenChart();

static void activateTab(Screen target, bool sendPage)
{
    if (target >= SCR_COUNT)
    {
        return;
    }

    s_active = target;

    for (int i = 0; i < SCR_COUNT; ++i)
    {
        if (s_screen[i] == nullptr)
        {
            continue;
        }

        if (i == (int)target)
        {
            lv_obj_clear_flag(s_screen[i], LV_OBJ_FLAG_HIDDEN);
        }
        else
        {
            lv_obj_add_flag(s_screen[i], LV_OBJ_FLAG_HIDDEN);
        }

        if (s_tabBtn[i] != nullptr)
        {
            lv_obj_set_style_bg_color(s_tabBtn[i],
                                      lv_color_hex(i == (int)target ? COL_ACCENT : COL_PANEL), 0);
        }
    }

    // Одразу наповнюємо нову вкладку, не чекаючи наступного тику.
    g_state.snapshot(&s_snap);
    switch (target)
    {
    case SCR_MONITOR:
        refreshDashboard();
        break;
    case SCR_TESTS:
        refreshTests();
        break;
    case SCR_SESSION:
        refreshSession();
        break;
    default:
        break;
    }

    if (sendPage)
    {
        g_link.sendPage(PAGE_NAMES[target]);
        logf("[UI] вкладка=%s", PAGE_NAMES[target]);
    }
}

static void onTabClicked(lv_event_t* e)
{
    Screen target = (Screen)(lv_uintptr_t)lv_event_get_user_data(e);
    if (target >= SCR_COUNT)
    {
        return;
    }

    activateTab(target, true);
}

static void onStressClicked(lv_event_t* e)
{
    const char* target = (const char*)lv_event_get_user_data(e);
    if (target != nullptr)
    {
        if (strcmp(target, "STOP") == 0)
        {
            g_link.sendStressStop();
        }
        else
        {
            g_link.sendStressStart(target);
        }
        logf("[UI] stress target=%s", target);
    }
}

static void onSessionResetClicked(lv_event_t* e)
{
    (void)e;
    g_link.sendSessionReset();
    logLn("[UI] session_reset");
}

static void onChartClicked(lv_event_t* e)
{
    const char* chart = (const char*)lv_event_get_user_data(e);
    openFullscreenChart(chart != nullptr &&
                        strcmp(chart, "CPU") == 0);
    logf("[UI] chart=%s", chart != nullptr ? chart : "");
}

// ---------- екрани ----------
static lv_obj_t* makeScreen(lv_obj_t* parent)
{
    lv_obj_t* scr = lv_obj_create(parent);
    lv_obj_set_size(scr, SCREEN_W, CONTENT_H);
    lv_obj_set_pos(scr, 0, CONTENT_Y);
    lv_obj_set_style_bg_color(scr, lv_color_hex(COL_BG), 0);
    lv_obj_set_style_bg_opa(scr, LV_OPA_COVER, 0);
    lv_obj_set_style_border_width(scr, 0, 0);
    lv_obj_set_style_radius(scr, 0, 0);
    lv_obj_set_style_pad_all(scr, 8, 0);
    lv_obj_clear_flag(scr, LV_OBJ_FLAG_SCROLLABLE);
    return scr;
}

static lv_obj_t* makeMetricRow(lv_obj_t* parent, const char* title, uint32_t color,
                               lv_obj_t** barOut, lv_obj_t** labelOut)
{
    lv_obj_t* row = lv_obj_create(parent);
    lv_obj_set_size(row, SCREEN_W - 16, 54);
    lv_obj_set_style_bg_color(row, lv_color_hex(COL_PANEL), 0);
    lv_obj_set_style_bg_opa(row, LV_OPA_COVER, 0);
    lv_obj_set_style_border_width(row, 0, 0);
    lv_obj_set_style_radius(row, 10, 0);
    lv_obj_set_style_pad_all(row, 8, 0);
    lv_obj_clear_flag(row, LV_OBJ_FLAG_SCROLLABLE);

    lv_obj_t* caption = makeLabel(row, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(caption, title);
    lv_obj_set_pos(caption, 0, 0);

    lv_obj_t* value = makeLabel(row, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(value, "--");
    lv_obj_align(value, LV_ALIGN_TOP_RIGHT, 0, 0);
    // CPU і GPU фарбують лише фрагмент температури через "#RRGGBB ... #".
    // Без цього маркери друкувалися б як звичайний текст.
    lv_label_set_recolor(value, true);

    lv_obj_t* bar = lv_bar_create(row);
    lv_obj_set_width(bar, SCREEN_W - 16 - 16);
    lv_obj_set_pos(bar, 0, 26);
    styleBar(bar, color);

    *barOut = bar;
    *labelOut = value;
    return row;
}

static void buildStatusBar()
{
    lv_obj_t* bar = lv_obj_create(s_root);
    lv_obj_set_size(bar, SCREEN_W, STATUS_H);
    lv_obj_set_pos(bar, 0, 0);
    lv_obj_set_style_bg_color(bar, lv_color_hex(COL_PANEL), 0);
    lv_obj_set_style_bg_opa(bar, LV_OPA_COVER, 0);
    lv_obj_set_style_border_width(bar, 0, 0);
    lv_obj_set_style_radius(bar, 0, 0);
    lv_obj_set_style_pad_all(bar, 6, 0);
    lv_obj_clear_flag(bar, LV_OBJ_FLAG_SCROLLABLE);

    s_statusPc = makeLabel(bar, &lv_font_ui_20, COL_DANGER);
    lv_label_set_text(s_statusPc, "PC OFFLINE");
    lv_obj_align(s_statusPc, LV_ALIGN_LEFT_MID, 2, 0);

    // Годинник замість лічильників TX/RX: у правому куті.
    s_statusLink = makeLabel(bar, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_statusLink, "--:--");
    lv_obj_align(s_statusLink, LV_ALIGN_RIGHT_MID, -2, 0);
}

static void buildTabs()
{
    const int32_t tabW = SCREEN_W / SCR_COUNT;

    for (int i = 0; i < SCR_COUNT; ++i)
    {
        lv_obj_t* btn = makeButton(s_root, TAB_TITLES[i], &lv_font_ui_20,
                                   i == 0 ? COL_ACCENT : COL_PANEL, TABS_H - 6);
        lv_obj_set_width(btn, tabW - 6);
        lv_obj_set_pos(btn, i * tabW + 3, SCREEN_H - TABS_H + 3);
        lv_obj_add_event_cb(btn, onTabClicked, LV_EVENT_CLICKED, (void*)(lv_uintptr_t)i);
        s_tabBtn[i] = btn;
    }
}

static void buildDashboard()
{
    lv_obj_t* scr = makeScreen(s_root);

    lv_obj_t* cpuRow = makeMetricRow(scr, "CPU", COL_ACCENT, &s_cpuBar, &s_cpuLabel);
    lv_obj_set_pos(cpuRow, 0, 0);

    lv_obj_t* gpuRow = makeMetricRow(scr, "GPU", COL_WARN, &s_gpuBar, &s_gpuLabel);
    lv_obj_set_pos(gpuRow, 0, 58);

    lv_obj_t* ramRow = makeMetricRow(scr, "RAM", COL_OK, &s_ramBar, &s_ramLabel);
    lv_obj_set_pos(ramRow, 0, 116);

    // У контент-зоні вкладки лишається 218 px (234 - 2*8 padding).
    // Три рядки по 54 із зазором 4 та панель мережі 40 px вкладаються
    // рівно: 116 + 54 + 4 + 40 = 214.
    lv_obj_t* netPanel = lv_obj_create(scr);
    lv_obj_set_size(netPanel, SCREEN_W - 16, 40);
    lv_obj_set_pos(netPanel, 0, 174);
    stylePanel(netPanel);
    lv_obj_set_style_pad_all(netPanel, 4, 0);

    // Два окремі рядки: довга IP-адреса згори, ping і країна знизу.
    // Раніше все було в одному рядку і при довгих IPv6 накладалося.
    s_netLabel = makeLabel(netPanel, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_netLabel, "Мережа: --");
    lv_obj_set_pos(s_netLabel, 0, 0);

    s_netSpeed = makeLabel(netPanel, &lv_font_ui_14, COL_TEXT_DIM);
    lv_label_set_text(s_netSpeed, "");
    lv_obj_set_pos(s_netSpeed, 0, 20);

    s_screen[SCR_MONITOR] = scr;
}

static void buildTests()
{
    lv_obj_t* scr = makeScreen(s_root);
    lv_obj_clear_flag(scr, LV_OBJ_FLAG_SCROLLABLE);

    const int32_t gap = 8;
    const int32_t btnW = (SCREEN_W - 16 - gap) / 2;
    const int32_t btnH = 66;
    const char* names[5] = { "CPU", "GPU", "RAM", "EXTREME", "STOP" };
    const char* targets[5] = { "CPU", "GPU", "RAM", "ALL", "STOP" };

    for (int i = 0; i < 5; i++)
    {
        uint32_t color = i == 3 ? COL_WARN : (i == 4 ? COL_DANGER : COL_PANEL);
        lv_obj_t* btn = makeButton(scr, names[i], &lv_font_ui_20, color, btnH);
        lv_obj_set_width(btn, i == 4 ? SCREEN_W - 16 : btnW);
        if (i < 4)
        {
            // makeScreen уже додає відступ 8 px: координати всередині
            // контент-зони починаються з нуля, інакше правий стовпець
            // виходив за екран на 8 px.
            lv_obj_set_pos(btn, (i % 2) * (btnW + gap),
                           (i / 2) * (btnH + gap));
        }
        else
        {
            lv_obj_set_pos(btn, 0, 2 * (btnH + gap));
        }

        lv_obj_add_event_cb(btn, onStressClicked, LV_EVENT_CLICKED,
                            (void*)targets[i]);
        s_stressButtons[i] = btn;
    }

    s_screen[SCR_TESTS] = scr;
}

static void buildSession()
{
    lv_obj_t* scr = makeScreen(s_root);
    lv_obj_clear_flag(scr, LV_OBJ_FLAG_SCROLLABLE);

    lv_obj_t* timePanel = lv_obj_create(scr);
    lv_obj_set_size(timePanel, SCREEN_W - 16, 82);
    lv_obj_set_pos(timePanel, 0, 0);
    stylePanel(timePanel);

    s_sessionTime = makeLabel(timePanel, &lv_font_ui_28, COL_TEXT);
    lv_label_set_text(s_sessionTime, "Час: --:--");
    lv_obj_set_pos(s_sessionTime, 8, 6);

    s_sessionMaxCpu = makeLabel(timePanel, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_sessionMaxCpu, "Max CPU: --°C");
    lv_obj_set_pos(s_sessionMaxCpu, 8, 44);

    s_sessionMaxGpu = makeLabel(timePanel, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_sessionMaxGpu, "Max GPU: --°C");
    lv_obj_align(s_sessionMaxGpu, LV_ALIGN_TOP_RIGHT, -8, 44);

    s_sessionAvgCpu = makeLabel(scr, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_sessionAvgCpu, "Середня CPU: --%");
    lv_obj_set_pos(s_sessionAvgCpu, 8, 88);

    const int32_t btnW = (SCREEN_W - 16 - 8) / 2;
    lv_obj_t* cpuChart = makeButton(scr, "Графік CPU",
                                    &lv_font_ui_20, COL_PANEL, 56);
    lv_obj_set_width(cpuChart, btnW);
    lv_obj_set_pos(cpuChart, 0, 120);
    lv_obj_add_event_cb(cpuChart, onChartClicked, LV_EVENT_CLICKED,
                        (void*)"CPU");

    lv_obj_t* gpuChart = makeButton(scr, "Графік GPU",
                                    &lv_font_ui_20, COL_PANEL, 56);
    lv_obj_set_width(gpuChart, btnW);
    lv_obj_set_pos(gpuChart, btnW + 8, 120);
    lv_obj_add_event_cb(gpuChart, onChartClicked, LV_EVENT_CLICKED,
                        (void*)"GPU");

    lv_obj_t* reset = makeButton(scr, "Скинути сеанс",
                                 &lv_font_ui_20, COL_DANGER, 32);
    lv_obj_set_width(reset, SCREEN_W - 16);
    lv_obj_set_pos(reset, 0, 182);
    lv_obj_add_event_cb(reset, onSessionResetClicked, LV_EVENT_CLICKED, nullptr);

    s_screen[SCR_SESSION] = scr;
}

static void onFullscreenBack(lv_event_t* e)
{
    (void)e;
    s_fullscreenChartMode = false;
    lv_scr_load(s_root);
    activateTab(SCR_SESSION, false);
}

static void openFullscreenChart(bool cpu)
{
    s_fullscreenChartCpu = cpu;
    s_fullscreenChartMode = true;

    if (s_fullscreenChartScreen == nullptr)
    {
        s_fullscreenChartScreen = lv_obj_create(nullptr);
        lv_obj_set_size(s_fullscreenChartScreen, SCREEN_W, SCREEN_H);
        lv_obj_set_style_bg_color(s_fullscreenChartScreen,
                                  lv_color_hex(COL_BG), 0);
        lv_obj_set_style_bg_opa(s_fullscreenChartScreen, LV_OPA_COVER, 0);
        lv_obj_set_style_border_width(s_fullscreenChartScreen, 0, 0);
        lv_obj_set_style_pad_all(s_fullscreenChartScreen, 0, 0);
        lv_obj_clear_flag(s_fullscreenChartScreen, LV_OBJ_FLAG_SCROLLABLE);

        lv_obj_t* back = makeButton(s_fullscreenChartScreen, "< Назад",
                                    &lv_font_ui_20, COL_PANEL, 28);
        lv_obj_set_width(back, 112);
        lv_obj_set_pos(back, 4, 4);
        lv_obj_add_event_cb(back, onFullscreenBack, LV_EVENT_CLICKED, nullptr);

        s_fullscreenChartTitle = makeLabel(s_fullscreenChartScreen,
                                           &lv_font_ui_20, COL_TEXT);
        lv_obj_set_width(s_fullscreenChartTitle, SCREEN_W - 124);
        lv_obj_set_pos(s_fullscreenChartTitle, 124, 8);

        s_fullscreenChart = lv_chart_create(s_fullscreenChartScreen);
        lv_obj_set_pos(s_fullscreenChart, 8, 36);
        lv_obj_set_size(s_fullscreenChart, SCREEN_W - 16, SCREEN_H - 44);
        lv_chart_set_type(s_fullscreenChart, LV_CHART_TYPE_LINE);
        lv_chart_set_point_count(s_fullscreenChart, 80);
        lv_chart_set_range(s_fullscreenChart, LV_CHART_AXIS_PRIMARY_Y, 30, 100);
        lv_chart_set_div_line_count(s_fullscreenChart, 5, 8);
        lv_obj_set_style_bg_color(s_fullscreenChart,
                                  lv_color_hex(COL_PANEL), 0);
        lv_obj_set_style_border_width(s_fullscreenChart, 0, 0);
        lv_obj_set_style_line_width(s_fullscreenChart, 2, LV_PART_ITEMS);

        s_fullscreenChartSeries = lv_chart_add_series(
            s_fullscreenChart, lv_color_hex(COL_TEMP_OK),
            LV_CHART_AXIS_PRIMARY_Y);
    }

    lv_scr_load(s_fullscreenChartScreen);
    refreshFullscreenChart();
}

static void refreshFullscreenChart()
{
    if (s_fullscreenChart == nullptr ||
        s_fullscreenChartSeries == nullptr)
    {
        return;
    }

    g_state.snapshot(&s_snap);
    const TelemetryView& t = s_snap.tele;
    char title[96];
    int current = s_fullscreenChartCpu ? t.cpuTemp : t.gpuTemp;
    int maximum = s_fullscreenChartCpu ? t.maxCpuTemp : t.maxGpuTemp;

    snprintf(title, sizeof(title), "%s: %d°C (Max %d°C)",
             s_fullscreenChartCpu ? "CPU" : "GPU",
             current > 0 ? current : 0,
             maximum > 0 ? maximum : 0);
    setLabelIfChanged(s_fullscreenChartTitle, title);

    lv_chart_set_all_value(s_fullscreenChart,
                           s_fullscreenChartSeries,
                           LV_CHART_POINT_NONE);

    uint8_t count = s_fullscreenChartCpu
        ? s_snap.cpuTempHistoryCount
        : s_snap.gpuTempHistoryCount;
    if (count > 80)
    {
        count = 80;
    }

    for (uint8_t i = 0; i < count; i++)
    {
        int value = s_fullscreenChartCpu
            ? s_snap.cpuTempHistory[i]
            : s_snap.gpuTempHistory[i];

        // Абсолютний індекс, а не set_next_value: інакше після
        // set_all_value покажчик зсуву «пливе» і лінія зʼїжджає.
        lv_chart_set_value_by_id(s_fullscreenChart,
                                 s_fullscreenChartSeries,
                                 i,
                                 value > 0 ? value : LV_CHART_POINT_NONE);
    }
    lv_chart_set_x_start_point(s_fullscreenChart,
                               s_fullscreenChartSeries,
                               0);
    lv_chart_refresh(s_fullscreenChart);
}

static void buildOfflineOverlay()
{
    s_offlineOverlay = lv_obj_create(s_root);
    lv_obj_set_size(s_offlineOverlay, SCREEN_W, CONTENT_H);
    lv_obj_set_pos(s_offlineOverlay, 0, CONTENT_Y);
    lv_obj_set_style_bg_color(s_offlineOverlay, lv_color_hex(COL_BG), 0);
    lv_obj_set_style_bg_opa(s_offlineOverlay, LV_OPA_80, 0);
    lv_obj_set_style_border_width(s_offlineOverlay, 0, 0);
    lv_obj_set_style_radius(s_offlineOverlay, 0, 0);
    lv_obj_clear_flag(s_offlineOverlay, LV_OBJ_FLAG_SCROLLABLE);
    // Прапорець CLICKABLE НЕ знімаємо: оверлей має перехоплювати
    // натискання в межах контент-зони, щоб користувач не натиснув
    // приховані кнопки (ВИМКНУТИ, СОН) або повзунки, поки ПК офлайн.
    // Нижня панель вкладок поза контент-зоною лишається клікабельною.

    lv_obj_t* label = lv_label_create(s_offlineOverlay);
    lv_obj_set_style_text_font(label, &lv_font_ui_28, 0);
    lv_obj_set_style_text_color(label, lv_color_hex(COL_DANGER), 0);
    lv_label_set_text(label, "PC OFFLINE");
    lv_obj_center(label);

    lv_obj_add_flag(s_offlineOverlay, LV_OBJ_FLAG_HIDDEN);
}

// ---------- оновлення зі стану ----------
// Годинник у статус-барі. Час приходить у tele раз на секунду, але
// між пакетами хвилину рахуємо самі: інакше при рідкісному tele
// (сторінка без телеметрії) годинник застигав би.
static void refreshClock()
{
    if (s_statusLink == nullptr)
    {
        return;
    }

    static char lastShown[8] = { 0 };
    static uint32_t lastBaseMs = 0;
    static int baseHour = -1;
    static int baseMinute = -1;
    static uint32_t lastTeleSeq = 0;

    char text[8];

    // Базу часу оновлюємо лише на новому пакеті tele (seq змінився).
    // Інакше на вкладках «ЗВУК»/«МЕДІА»/«СИСТЕМА» кожен тик скидав би
    // lastBaseMs на тому самому часі, і локальний відлік хвилин не йшов.
    if (s_snap.tele.valid && s_snap.tele.seq != lastTeleSeq)
    {
        lastTeleSeq = s_snap.tele.seq;

        // Перевіряємо довжину і кожну цифру: читання за межами
        // 4-символьного рядка "HH:mm" дало б сміття на екрані.
        bool havePcTime = (strlen(s_snap.tele.time) >= 5) &&
                          isdigit((unsigned char)s_snap.tele.time[0]) &&
                          isdigit((unsigned char)s_snap.tele.time[1]) &&
                          s_snap.tele.time[2] == ':' &&
                          isdigit((unsigned char)s_snap.tele.time[3]) &&
                          isdigit((unsigned char)s_snap.tele.time[4]);

        if (havePcTime)
        {
            // Час із ПК: базою стає останнє отримане значення.
            int hour = (s_snap.tele.time[0] - '0') * 10 + (s_snap.tele.time[1] - '0');
            int minute = (s_snap.tele.time[3] - '0') * 10 + (s_snap.tele.time[4] - '0');

            if (hour >= 0 && hour < 24 && minute >= 0 && minute < 60)
            {
                baseHour = hour;
                baseMinute = minute;
                lastBaseMs = millis();
            }
        }
    }

    if (baseHour < 0)
    {
        // ПК ще не надіслав час: показуємо прочерки, без вигаданого часу.
        text[0] = '-';
        text[1] = '-';
        text[2] = ':';
        text[3] = '-';
        text[4] = '-';
        text[5] = '\0';
    }
    else
    {
        // Локальний тік: одна хвилина після останнього пакета.
        uint32_t elapsedMin = (millis() - lastBaseMs) / 60000UL;
        int total = baseHour * 60 + baseMinute + (int)elapsedMin;
        total %= 24 * 60;

        int hour = total / 60;
        int minute = total % 60;

        snprintf(text, sizeof(text), "%02d:%02d", hour, minute);
    }

    if (strcmp(lastShown, text) == 0)
    {
        return;
    }

    copyUtf8(lastShown, sizeof(lastShown), text);
    setLabelIfChanged(s_statusLink, text);
}

static void refreshStatus()
{
    static bool lastOnline = false;
    static bool initialized = false;

    // Колір змінюємо лише на переході стану, інакше кожен тик смикає стиль.
    if (!initialized || lastOnline != s_snap.pcOnline)
    {
        initialized = true;
        lastOnline = s_snap.pcOnline;

        if (s_snap.pcOnline)
        {
            setLabelIfChanged(s_statusPc, "PC ONLINE");
            lv_obj_set_style_text_color(s_statusPc, lv_color_hex(COL_OK), 0);

            // Плата щойно побачила ПК: надсилаємо поточну вкладку, щоб
            // сервер одразу почав надсилати телеметрію без ручного
            // перемикання вкладок.
            g_link.sendPage(PAGE_NAMES[s_active]);
        }
        else
        {
            setLabelIfChanged(s_statusPc, "PC OFFLINE");
            lv_obj_set_style_text_color(s_statusPc, lv_color_hex(COL_DANGER), 0);
        }
    }

    // Годинник: час із ПК, між пакетами tele хвилини рахуються локально.
    refreshClock();

    if (s_snap.pcOnline)
    {
        lv_obj_add_flag(s_offlineOverlay, LV_OBJ_FLAG_HIDDEN);
    }
    else
    {
        lv_obj_clear_flag(s_offlineOverlay, LV_OBJ_FLAG_HIDDEN);
    }
}

static void refreshDashboard()
{
    if (!s_snap.tele.valid)
    {
        return;
    }

    const TelemetryView& t = s_snap.tele;

    // #RRGGBB і "#" додають 9 символів на кожну температуру, тому
    // буфер більший за значення, які реально друкуються.
    char text[96];

    lv_bar_set_value(s_cpuBar, t.cpuLoad, LV_ANIM_OFF);
    // Вати замість частоти. Якщо датчика потужності немає (ноутбук),
    // блоку ват просто немає: ні "0 Вт", ні "N/A".
    // Колір ставиться лише на фрагмент температури (appendTemp),
    // решта рядка лишається звичайним кольором тексту.
    {
        int pos = snprintf(text, sizeof(text), "%d%%", t.cpuLoad);
        if (pos < 0 || (size_t)pos >= sizeof(text))
        {
            pos = 0;
            text[0] = '\0';
        }

        pos = appendTemp(text, sizeof(text), pos, t.cpuTemp, CPU_TEMP_CRIT);

        if (t.cpuPower >= 0)
        {
            snprintf(text + pos, sizeof(text) - (size_t)pos, "  %d Вт", t.cpuPower);
        }
    }
    setLabelIfChanged(s_cpuLabel, text);

    lv_bar_set_value(s_gpuBar, t.gpuLoad, LV_ANIM_OFF);
    {
        int pos = snprintf(text, sizeof(text), "%d%%", t.gpuLoad);
        if (pos < 0 || (size_t)pos >= sizeof(text))
        {
            pos = 0;
            text[0] = '\0';
        }

        pos = appendTemp(text, sizeof(text), pos, t.gpuTemp, GPU_TEMP_CRIT);

        if (t.gpuEstimated)
        {
            int written = snprintf(text + pos, sizeof(text) - (size_t)pos, " iGPU");
            pos = clampPos(pos + written, sizeof(text));
        }

        if (t.gpuPower >= 0)
        {
            snprintf(text + pos, sizeof(text) - (size_t)pos, "  %d Вт", t.gpuPower);
        }
    }
    setLabelIfChanged(s_gpuLabel, text);

    lv_bar_set_value(s_ramBar, t.ramPct, LV_ANIM_OFF);
    snprintf(text, sizeof(text), "%d%%  %.1f/%.1f ГБ",
             t.ramPct, (double)t.ramUsed, (double)t.ramTotal);
    setLabelIfChanged(s_ramLabel, text);

    if (s_snap.net.valid)
    {
        const NetworkView& n = s_snap.net;

        // Верхній рядок: IP сервера (може бути довгим IPv6).
        if (n.ip[0] != '\0')
        {
            snprintf(text, sizeof(text), "%s", n.ip);
        }
        else
        {
            snprintf(text, sizeof(text), "IP: --");
        }
        setLabelIfChanged(s_netLabel, text);

        // Нижній рядок: програма, ping, країна і швидкості.
        char pingText[24];
        if (n.ping >= 0)
        {
            snprintf(pingText, sizeof(pingText), "%d мс", n.ping);
        }
        else
        {
            snprintf(pingText, sizeof(pingText), "ping N/A");
        }

        // Лише ASCII: у lv_font_ui_14 немає "·", "↓" та "↑", і замість
        // них малюються порожні прямокутники.
        if (n.app[0] != '\0' && n.country[0] != '\0')
        {
            snprintf(text, sizeof(text), "%s | %s | %s | DL:%.1f UL:%.1f МБ/с",
                     n.app, n.country, pingText,
                     (double)n.downloadMBps, (double)n.uploadMBps);
        }
        else if (n.app[0] != '\0')
        {
            snprintf(text, sizeof(text), "%s | %s | DL:%.1f UL:%.1f МБ/с",
                     n.app, pingText,
                     (double)n.downloadMBps, (double)n.uploadMBps);
        }
        else
        {
            snprintf(text, sizeof(text), "%s | DL:%.1f UL:%.1f МБ/с",
                     pingText, (double)n.downloadMBps, (double)n.uploadMBps);
        }
        setLabelIfChanged(s_netSpeed, text);
    }
}

static void refreshTests()
{
    const char* status = s_snap.tele.stress;
    bool active = s_snap.tele.valid && s_snap.tele.stressActive &&
                  s_snap.pcOnline;

    const char* targets[5] = { "CPU", "GPU", "RAM", "ALL", "STOP" };
    for (int i = 0; i < 5; i++)
    {
        bool selected = false;
        if (active)
        {
            if (i == 3)
            {
                selected = strstr(status, "CPU") != nullptr &&
                           strstr(status, "GPU") != nullptr &&
                           strstr(status, "RAM") != nullptr;
            }
            else if (i < 3)
            {
                selected = strstr(status, targets[i]) != nullptr;
            }
        }

        uint32_t color = selected ? COL_ACCENT :
                         (i == 3 ? COL_WARN : (i == 4 ? COL_DANGER : COL_PANEL));
        if (s_stressButtons[i] != nullptr)
        {
            lv_obj_set_style_bg_color(s_stressButtons[i],
                                      lv_color_hex(color), 0);
        }
    }
}

static void refreshSession()
{
    if (!s_snap.tele.valid)
    {
        return;
    }

    const TelemetryView& t = s_snap.tele;
    char text[64];

    int seconds = t.sessionSec > 0 ? t.sessionSec : 0;
    int hours = seconds / 3600;
    int minutes = (seconds / 60) % 60;
    int secs = seconds % 60;
    if (hours > 0)
    {
        snprintf(text, sizeof(text), "Час: %02d:%02d:%02d",
                 hours, minutes, secs);
    }
    else
    {
        snprintf(text, sizeof(text), "Час: %02d:%02d", minutes, secs);
    }
    setLabelIfChanged(s_sessionTime, text);

    snprintf(text, sizeof(text), "Max CPU: %d°C", t.maxCpuTemp);
    setLabelIfChanged(s_sessionMaxCpu, text);

    snprintf(text, sizeof(text), "Max GPU: %d°C", t.maxGpuTemp);
    setLabelIfChanged(s_sessionMaxGpu, text);

    snprintf(text, sizeof(text), "Середня CPU: %.1f%%",
             (double)t.avgCpuLoad);
    setLabelIfChanged(s_sessionAvgCpu, text);
}

// ---------- LVGL ----------
static void dispFlush(lv_disp_drv_t* drv, const lv_area_t* area, lv_color_t* color_p)
{
    lgfx::LGFX_Device& lcd = display::lcd();
    const int32_t w = area->x2 - area->x1 + 1;
    const int32_t h = area->y2 - area->y1 + 1;

    lcd.startWrite();
    lcd.setAddrWindow(area->x1, area->y1, w, h);

    // ILI9488 по SPI працює лише в 18-бітному режимі (Panel_ILI948x: будь-яка
    // глибина при bus_spi стає rgb888_3Byte). Якщо віддати буфер як uint16_t*
    // або rgb565_t*, LovyanGFX побачить збіг глибин, виставить no_convert
    // і зашле сирі 16-бітні байти в 18-бітну панель - чорний стає синім,
    // білий текст зникає. Тому конвертуємо RGB565 -> RGB888 явно.
    display::writePixelsLvgl(color_p, (size_t)w * (size_t)h);

    lcd.endWrite();

    lv_disp_flush_ready(drv);
}

// Стан логу натискань: поза колбеком, щоб скидатись і на відпусканні.
static uint32_t s_touchLastLogMs = 0;
static int32_t  s_touchLastX = -1;
static int32_t  s_touchLastY = -1;
static bool     s_touchWasPressed = false;

static void touchRead(lv_indev_drv_t* drv, lv_indev_data_t* data)
{
    (void)drv;

    int32_t x = 0;
    int32_t y = 0;

    if (display::readTouch(&x, &y))
    {
        data->state = LV_INDEV_STATE_PRESSED;
        data->point.x = (lv_coord_t)x;
        data->point.y = (lv_coord_t)y;

        // Лог натискань у USB CDC: показує, чи доходить тач до LVGL
        // і чи застосоване калібрування з NVS. Обмежено за частотою,
        // щоб не залити порт під час утримання пальця.
        uint32_t now = millis();
        bool moved = (x - s_touchLastX > 3) || (s_touchLastX - x > 3) ||
                     (y - s_touchLastY > 3) || (s_touchLastY - y > 3);

        if (!s_touchWasPressed || (now - s_touchLastLogMs >= 150 && moved))
        {
            s_touchLastLogMs = now;
            s_touchLastX = x;
            s_touchLastY = y;
            logf("[TOUCH] x=%ld y=%ld", (long)x, (long)y);
        }

        s_touchWasPressed = true;
    }
    else
    {
        data->state = LV_INDEV_STATE_RELEASED;

        if (s_touchWasPressed)
        {
            s_touchWasPressed = false;
            logf("[TOUCH] released (last x=%ld y=%ld)",
                 (long)s_touchLastX, (long)s_touchLastY);
        }
    }
}

static void initLvgl()
{
    lv_init();

    static constexpr size_t BUF_PX = SCREEN_W * 40;
    const size_t bytes = BUF_PX * sizeof(lv_color_t);

    s_buf1 = (lv_color_t*)heap_caps_malloc(bytes, MALLOC_CAP_DMA | MALLOC_CAP_INTERNAL);
    s_buf2 = (lv_color_t*)heap_caps_malloc(bytes, MALLOC_CAP_DMA | MALLOC_CAP_INTERNAL);

    if (s_buf1 == nullptr)
    {
        logLn("[UI] НЕ ВДАЛОСЬ виділити буфер LVGL у внутрішній RAM");
        return;
    }

    lv_disp_draw_buf_init(&s_drawBuf, s_buf1, s_buf2, BUF_PX);

    lv_disp_drv_init(&s_dispDrv);
    s_dispDrv.hor_res = SCREEN_W;
    s_dispDrv.ver_res = SCREEN_H;
    s_dispDrv.flush_cb = dispFlush;
    s_dispDrv.draw_buf = &s_drawBuf;
    lv_disp_drv_register(&s_dispDrv);

    lv_indev_drv_init(&s_indevDrv);
    s_indevDrv.type = LV_INDEV_TYPE_POINTER;
    s_indevDrv.read_cb = touchRead;
    lv_indev_t* indev = lv_indev_drv_register(&s_indevDrv);

    // Курсор не потрібен: тач безпосередній.
    (void)indev;
}

static void buildRoot()
{
    s_root = lv_obj_create(nullptr);
    lv_obj_set_style_bg_color(s_root, lv_color_hex(COL_BG), 0);
    lv_obj_set_style_bg_opa(s_root, LV_OPA_COVER, 0);
    lv_obj_set_style_border_width(s_root, 0, 0);
    lv_obj_set_style_pad_all(s_root, 0, 0);
    lv_obj_clear_flag(s_root, LV_OBJ_FLAG_SCROLLABLE);

    buildStatusBar();
    buildTabs();

    buildDashboard();
    buildTests();
    buildSession();

    for (int i = 1; i < SCR_COUNT; ++i)
    {
        lv_obj_add_flag(s_screen[i], LV_OBJ_FLAG_HIDDEN);
    }

    buildOfflineOverlay();

    lv_scr_load(s_root);
}

} // namespace

void begin()
{
    initLvgl();

    if (s_buf1 == nullptr)
    {
        return;
    }


    buildRoot();
    s_lastRefresh = millis();

    // Початкова синхронізація вкладки: сервер одразу починає надсилати
    // телеметрію для dashboard без ручного перемикання.
    g_link.sendPage(PAGE_NAMES[s_active]);
}

void tick()
{
    if (s_root == nullptr)
    {
        return;
    }

    // LV_TICK_CUSTOM = 0, тому LVGL НЕ бере час сам: без lv_tick_inc()
    // таймери не спрацьовують, lv_timer_handler() нічого не робить,
    // і жодне натискання не обробляється (кнопки "мертві").
    // Функція сама рахує різницю від попереднього виклику.
    static uint32_t s_lastTickMs = 0;
    uint32_t nowMs = millis();
    uint32_t elapsed = nowMs - s_lastTickMs;
    if (elapsed > 0)
    {
        s_lastTickMs = nowMs;
        lv_tick_inc(elapsed);
    }

    lv_timer_handler();

    uint32_t now = millis();
    if (now - s_lastRefresh >= 120)
    {
        s_lastRefresh = now;
        g_state.snapshot(&s_snap);

        if (s_fullscreenChartMode)
        {
            refreshFullscreenChart();
        }
        else
        {
            // Оновлюємо лише те, що зараз видно: зайві перемальовки
            // на 40 МГц SPI помітно знижують плавність.
            refreshStatus();

            switch (s_active)
            {
            case SCR_MONITOR:
                refreshDashboard();
                break;
            case SCR_TESTS:
                refreshTests();
                break;
            case SCR_SESSION:
                refreshSession();
                break;
            default:
                break;
            }
        }
    }
}

void taskThunk(void* arg)
{
    (void)arg;

    // Watchdog на UI-задачі: якщо LVGL зависне, плата перезавантажиться.
    // В Arduino-ESP32 TWDT уже ініціалізовано ядром до setup(), тому
    // esp_task_wdt_init(30, true) повертає ESP_ERR_INVALID_STATE - це не
    // помилка, просто додаємо задачу до вже налаштованого WDT.
    esp_err_t err = esp_task_wdt_init(30, true);
    bool wdtOk = (err == ESP_OK || err == ESP_ERR_INVALID_STATE) &&
                 (esp_task_wdt_add(nullptr) == ESP_OK);

    for (;;)
    {
        tick();

        if (wdtOk)
        {
            esp_task_wdt_reset();
        }

        vTaskDelay(pdMS_TO_TICKS(5));
    }
}

} // namespace ui
