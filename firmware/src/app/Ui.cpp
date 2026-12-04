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
    SCR_DASHBOARD = 0,
    SCR_AUDIO,
    SCR_MEDIA,
    SCR_SYSTEM,
    SCR_COUNT
};

static const char* PAGE_NAMES[SCR_COUNT] = { "dashboard", "audio", "media", "system" };
static const char* TAB_TITLES[SCR_COUNT] = { "ОГЛЯД", "ЗВУК", "МЕДІА", "СИСТЕМА" };

// ---------- LVGL буфери ----------
static lv_disp_draw_buf_t s_drawBuf;
static lv_color_t* s_buf1 = nullptr;
static lv_color_t* s_buf2 = nullptr;
static lv_disp_drv_t s_dispDrv;
static lv_indev_drv_t s_indevDrv;

// ---------- віджети ----------
static lv_obj_t* s_root = nullptr;
static lv_obj_t* s_statusPc = nullptr;
static lv_obj_t* s_statusProfile = nullptr;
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

// System: лічильники TX/RX переїхали сюди (у статус-барі тепер годинник).
static lv_obj_t* s_systemCounters = nullptr;

// Audio
static lv_obj_t* s_masterSlider = nullptr;
static lv_obj_t* s_masterLabel = nullptr;
static lv_obj_t* s_muteBtn = nullptr;
static lv_obj_t* s_micBtn = nullptr;
static lv_obj_t* s_appRows[MAX_APPS] = { nullptr };
static lv_obj_t* s_appName[MAX_APPS] = { nullptr };
static lv_obj_t* s_appSlider[MAX_APPS] = { nullptr };
static lv_obj_t* s_appMute[MAX_APPS] = { nullptr };
static lv_obj_t* s_appEmptyLabel = nullptr;
static char      s_appRowName[MAX_APPS][NAME_LEN + 1];

// Media
static lv_obj_t* s_mediaTitle = nullptr;
static lv_obj_t* s_mediaArtist = nullptr;
static lv_obj_t* s_mediaState = nullptr;
static lv_obj_t* s_mediaToggleLabel = nullptr;

// Обкладинка: пікселі живуть у PSRAM, дескриптор LVGL лише посилається
// на них. Буфер не перевиділяється на кожен трек.
static lv_obj_t*      s_mediaArt = nullptr;
static uint8_t*       s_artPixels = nullptr;
static lv_img_dsc_t   s_artDsc;
static int            s_artShown = 0;

// Dashboard: ігровий вигляд поверх звичайних показників.
static lv_obj_t* s_dashGame = nullptr;
static lv_obj_t* s_gameGpuValue = nullptr;
static lv_obj_t* s_gameGpuBar = nullptr;
static lv_obj_t* s_gamePingValue = nullptr;
static lv_obj_t* s_gameServerValue = nullptr;
static lv_obj_t* s_gameInfoValue = nullptr;
static bool      s_gameViewActive = false;
static bool      s_autoSwitched = false;
static Screen    s_tabBeforeGame = SCR_DASHBOARD;
static char      s_lastProfileTag[PROFILE_TAG_LEN + 1] = { 0 };

// System
static lv_obj_t* s_brightSlider = nullptr;
static lv_obj_t* s_brightLabel = nullptr;

static Screen s_active = SCR_DASHBOARD;
static bool   s_syncing = false;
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

// Товстий ползунок: сама смуга 26 px, повзунок 44x44.
static lv_obj_t* makeSlider(lv_obj_t* parent, int32_t w)
{
    lv_obj_t* slider = lv_slider_create(parent);
    lv_obj_set_width(slider, w);
    lv_obj_set_height(slider, 26);
    lv_slider_set_range(slider, 0, 100);
    lv_slider_set_value(slider, 0, LV_ANIM_OFF);

    lv_obj_set_style_bg_color(slider, lv_color_hex(COL_PANEL_HI), LV_PART_MAIN);
    lv_obj_set_style_radius(slider, 13, LV_PART_MAIN);

    lv_obj_set_style_bg_color(slider, lv_color_hex(COL_ACCENT), LV_PART_INDICATOR);
    lv_obj_set_style_radius(slider, 13, LV_PART_INDICATOR);

    lv_obj_set_style_bg_color(slider, lv_color_hex(COL_TEXT), LV_PART_KNOB);
    lv_obj_set_style_pad_all(slider, 10, LV_PART_KNOB);
    lv_obj_set_style_radius(slider, LV_RADIUS_CIRCLE, LV_PART_KNOB);

    return slider;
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
static void refreshAudio();
static void refreshMedia();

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
    case SCR_DASHBOARD:
        refreshDashboard();
        break;
    case SCR_AUDIO:
        refreshAudio();
        break;
    case SCR_MEDIA:
        refreshMedia();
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

    // Ручний вибір вкладки скасовує автоперемикання до кінця гри,
    // інакше користувача викидало б назад на Dashboard.
    if (s_autoSwitched)
    {
        s_autoSwitched = false;
        s_tabBeforeGame = target;
    }

    activateTab(target, true);
}

static void onMasterSlider(lv_event_t* e)
{
    lv_event_code_t code = lv_event_get_code(e);

    if (code == LV_EVENT_PRESSED)
    {
        // Палець тільки торкнувся: вже закриваємо вікно відлуння,
        // щоб перший же пакет з ПК не смикнув повзунок.
        g_link.suppressEcho();
        return;
    }

    if (code == LV_EVENT_RELEASED || code == LV_EVENT_PRESS_LOST)
    {
        // Після відпускання ПК ще може прислати запізніле підтвердження,
        // тому вікно продовжується, а не закривається.
        g_link.suppressEcho();
        return;
    }

    if (s_syncing)
    {
        return;
    }

    int value = (int)lv_slider_get_value(s_masterSlider);
    char text[16];
    snprintf(text, sizeof(text), "%d%%", value);
    lv_label_set_text(s_masterLabel, text);

    g_link.suppressEcho();
    g_link.sendVolume(value);
}

static void onMuteClicked(lv_event_t* e)
{
    bool muted = lv_obj_has_state(s_muteBtn, LV_STATE_CHECKED);
    g_link.suppressEcho(700);
    g_link.sendMute(muted);
}

static void onMicClicked(lv_event_t* e)
{
    bool muted = lv_obj_has_state(s_micBtn, LV_STATE_CHECKED);
    g_link.suppressEcho(700);
    g_link.sendMicMute(muted);
}

static void onAppSlider(lv_event_t* e)
{
    intptr_t index = (intptr_t)lv_event_get_user_data(e);
    if (index < 0 || index >= MAX_APPS)
    {
        return;
    }

    lv_event_code_t code = lv_event_get_code(e);

    if (code == LV_EVENT_PRESSED)
    {
        g_link.suppressEcho();
        return;
    }

    if (code == LV_EVENT_RELEASED || code == LV_EVENT_PRESS_LOST)
    {
        // Запізнілий apps з ПК не має повертати повзунок назад.
        g_link.suppressEcho();
        return;
    }

    if (s_syncing)
    {
        return;
    }

    int value = (int)lv_slider_get_value((lv_obj_t*)lv_event_get_target(e));
    g_link.suppressEcho();
    g_link.sendAppVolume(s_appRowName[index], value);
}

static void onAppMute(lv_event_t* e)
{
    intptr_t index = (intptr_t)lv_event_get_user_data(e);
    if (index < 0 || index >= MAX_APPS)
    {
        return;
    }

    bool muted = lv_obj_has_state((lv_obj_t*)lv_event_get_target(e), LV_STATE_CHECKED);
    g_link.suppressEcho(700);
    g_link.sendAppMute(s_appRowName[index], muted);
}

static void onMediaClicked(lv_event_t* e)
{
    const char* action = (const char*)lv_event_get_user_data(e);
    g_link.sendMedia(action);
}

static void onBrightness(lv_event_t* e)
{
    if (s_syncing)
    {
        return;
    }

    int value = (int)lv_slider_get_value(s_brightSlider);
    char text[16];
    snprintf(text, sizeof(text), "%d%%", value);
    lv_label_set_text(s_brightLabel, text);

    g_link.suppressEcho(700);
    g_link.sendBrightness(value);
}

static void onSystemClicked(lv_event_t* e)
{
    const char* action = (const char*)lv_event_get_user_data(e);
    g_link.sendSystem(action);
    logf("[UI] sys=%s", action);
}

static void closeConfirm();

static void onConfirmNo(lv_event_t* e)
{
    (void)e;
    closeConfirm();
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
    lv_obj_set_size(row, SCREEN_W - 16, 58);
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

    // Профіль стоїть одразу за "PC ONLINE"/"PC OFFLINE" (обидва ~110 px
    // шрифтом 20) і не наїжджає на нього.
    s_statusProfile = makeLabel(bar, &lv_font_ui_14, COL_TEXT);
    lv_label_set_text(s_statusProfile, "");
    lv_obj_align(s_statusProfile, LV_ALIGN_LEFT_MID, 118, 0);
    // Довга назва профілю не має залазити під годинник.
    lv_obj_set_width(s_statusProfile, 300);
    lv_label_set_long_mode(s_statusProfile, LV_LABEL_LONG_DOT);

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
    lv_obj_set_pos(gpuRow, 0, 62);

    lv_obj_t* ramRow = makeMetricRow(scr, "RAM", COL_OK, &s_ramBar, &s_ramLabel);
    lv_obj_set_pos(ramRow, 0, 124);

    // CONTENT_H = 234, три рядки по 58 з відступами займають 182,
    // тому панель мережі отримує 44 px і не виходить за екран.
    lv_obj_t* netPanel = lv_obj_create(scr);
    lv_obj_set_size(netPanel, SCREEN_W - 16, 44);
    lv_obj_set_pos(netPanel, 0, 186);
    stylePanel(netPanel);
    lv_obj_set_style_pad_all(netPanel, 4, 0);

    // Два окремі рядки: довга IP-адреса згори, ping і країна знизу.
    // Раніше все було в одному рядку і при довгих IPv6 накладалося.
    s_netLabel = makeLabel(netPanel, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_netLabel, "Мережа: --");
    lv_obj_set_pos(s_netLabel, 0, -2);

    s_netSpeed = makeLabel(netPanel, &lv_font_ui_14, COL_TEXT_DIM);
    lv_label_set_text(s_netSpeed, "");
    lv_obj_set_pos(s_netSpeed, 0, 20);

    // Ігровий вигляд: той самий екран Dashboard, але замість RAM і
    // звичайної панелі мережі - великий GPU, ping і сервер. Показується
    // лише при prof = game (див. applyProfileSwitch), тому елементи
    // лежать окремим контейнером поверх стандартних рядків.
    s_dashGame = lv_obj_create(scr);
    lv_obj_set_size(s_dashGame, SCREEN_W - 16, CONTENT_H - 16);
    lv_obj_set_pos(s_dashGame, 0, 0);
    lv_obj_set_style_bg_color(s_dashGame, lv_color_hex(COL_BG), 0);
    lv_obj_set_style_bg_opa(s_dashGame, LV_OPA_COVER, 0);
    lv_obj_set_style_border_width(s_dashGame, 0, 0);
    lv_obj_set_style_radius(s_dashGame, 0, 0);
    lv_obj_set_style_pad_all(s_dashGame, 0, 0);
    lv_obj_clear_flag(s_dashGame, LV_OBJ_FLAG_SCROLLABLE);
    lv_obj_add_flag(s_dashGame, LV_OBJ_FLAG_HIDDEN);

    lv_obj_t* gpuPanel = lv_obj_create(s_dashGame);
    lv_obj_set_size(gpuPanel, SCREEN_W - 16, 118);
    lv_obj_set_pos(gpuPanel, 0, 0);
    stylePanel(gpuPanel);

    lv_obj_t* gpuCaption = makeLabel(gpuPanel, &lv_font_ui_20, COL_TEXT_DIM);
    lv_label_set_text(gpuCaption, "GPU");
    lv_obj_set_pos(gpuCaption, 0, 0);

    s_gameGpuValue = makeLabel(gpuPanel, &lv_font_ui_28, COL_TEXT);
    lv_label_set_text(s_gameGpuValue, "--");
    // Тут теж фарбується лише температура, тому потрібен recolor.
    lv_label_set_recolor(s_gameGpuValue, true);
    lv_obj_set_pos(s_gameGpuValue, 0, 26);

    s_gameGpuBar = lv_bar_create(gpuPanel);
    lv_obj_set_width(s_gameGpuBar, SCREEN_W - 16 - 16);
    lv_obj_set_pos(s_gameGpuBar, 0, 70);
    styleBar(s_gameGpuBar, COL_WARN);

    lv_obj_t* netPanelGame = lv_obj_create(s_dashGame);
    lv_obj_set_size(netPanelGame, SCREEN_W - 16, 96);
    lv_obj_set_pos(netPanelGame, 0, 122);
    stylePanel(netPanelGame);

    s_gamePingValue = makeLabel(netPanelGame, &lv_font_ui_28, COL_OK);
    lv_label_set_text(s_gamePingValue, "ping --");
    lv_obj_set_pos(s_gamePingValue, 0, 0);

    s_gameServerValue = makeLabel(netPanelGame, &lv_font_ui_14, COL_TEXT);
    lv_label_set_text(s_gameServerValue, "");
    lv_obj_set_pos(s_gameServerValue, 0, 40);

    s_gameInfoValue = makeLabel(netPanelGame, &lv_font_ui_14, COL_TEXT_DIM);
    lv_label_set_text(s_gameInfoValue, "");
    lv_obj_set_pos(s_gameInfoValue, 0, 62);

    s_screen[SCR_DASHBOARD] = scr;
}

static void buildAudio()
{
    lv_obj_t* scr = makeScreen(s_root);
    lv_obj_set_style_pad_all(scr, 8, 0);

    // Майстер-гучність
    lv_obj_t* volPanel = lv_obj_create(scr);
    lv_obj_set_size(volPanel, SCREEN_W - 16, 54);
    lv_obj_set_pos(volPanel, 0, 0);
    stylePanel(volPanel);
    lv_obj_set_style_pad_all(volPanel, 4, 0);

    s_masterLabel = makeLabel(volPanel, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_masterLabel, "0%");
    lv_obj_set_pos(s_masterLabel, 0, 4);

    s_masterSlider = makeSlider(volPanel, SCREEN_W - 16 - 8 - 80);
    lv_obj_set_pos(s_masterSlider, 72, 6);
    lv_obj_add_event_cb(s_masterSlider, onMasterSlider, LV_EVENT_PRESSED, nullptr);
    lv_obj_add_event_cb(s_masterSlider, onMasterSlider, LV_EVENT_PRESSING, nullptr);
    lv_obj_add_event_cb(s_masterSlider, onMasterSlider, LV_EVENT_VALUE_CHANGED, nullptr);
    lv_obj_add_event_cb(s_masterSlider, onMasterSlider, LV_EVENT_RELEASED, nullptr);
    lv_obj_add_event_cb(s_masterSlider, onMasterSlider, LV_EVENT_PRESS_LOST, nullptr);

    // Mute / Mic
    s_muteBtn = makeButton(scr, "MUTE", &lv_font_ui_20, COL_PANEL, 58);
    lv_obj_set_width(s_muteBtn, (SCREEN_W - 24) / 2);
    lv_obj_set_pos(s_muteBtn, 0, 58);
    lv_obj_add_flag(s_muteBtn, LV_OBJ_FLAG_CHECKABLE);
    lv_obj_add_event_cb(s_muteBtn, onMuteClicked, LV_EVENT_VALUE_CHANGED, nullptr);

    s_micBtn = makeButton(scr, "MIC MUTE", &lv_font_ui_20, COL_PANEL, 58);
    lv_obj_set_width(s_micBtn, (SCREEN_W - 24) / 2);
    lv_obj_set_pos(s_micBtn, (SCREEN_W - 24) / 2 + 8, 58);
    lv_obj_add_flag(s_micBtn, LV_OBJ_FLAG_CHECKABLE);
    lv_obj_add_event_cb(s_micBtn, onMicClicked, LV_EVENT_VALUE_CHANGED, nullptr);

    // Список програм: прокручуваний контейнер під решту висоти.
    lv_obj_t* list = lv_obj_create(scr);
    lv_obj_set_size(list, SCREEN_W - 16, CONTENT_H - 124);
    lv_obj_set_pos(list, 0, 122);
    lv_obj_set_style_bg_opa(list, LV_OPA_TRANSP, 0);
    lv_obj_set_style_border_width(list, 0, 0);
    lv_obj_set_style_pad_all(list, 0, 0);
    lv_obj_set_style_pad_row(list, 6, 0);
    lv_obj_set_flex_flow(list, LV_FLEX_FLOW_COLUMN);
    lv_obj_set_scroll_dir(list, LV_DIR_VER);

    for (int i = 0; i < MAX_APPS; ++i)
    {
        // Flex-розмітка замість абсолютних координат: ползунок тягнеться,
        // кнопка M має фіксовану ширину, між ними гарантований відступ.
        lv_obj_t* row = lv_obj_create(list);
        lv_obj_set_size(row, SCREEN_W - 16, 56);
        lv_obj_set_style_bg_color(row, lv_color_hex(COL_PANEL), 0);
        lv_obj_set_style_bg_opa(row, LV_OPA_COVER, 0);
        lv_obj_set_style_border_width(row, 0, 0);
        lv_obj_set_style_radius(row, 10, 0);
        lv_obj_set_style_pad_all(row, 6, 0);
        lv_obj_set_style_pad_column(row, 12, 0);   // відступ між елементами
        lv_obj_clear_flag(row, LV_OBJ_FLAG_SCROLLABLE);
        lv_obj_add_flag(row, LV_OBJ_FLAG_HIDDEN);
        lv_obj_set_flex_flow(row, LV_FLEX_FLOW_ROW);
        lv_obj_set_flex_align(row, LV_FLEX_ALIGN_START, LV_FLEX_ALIGN_CENTER, LV_FLEX_ALIGN_CENTER);

        lv_obj_t* name = makeLabel(row, &lv_font_ui_14, COL_TEXT);
        lv_obj_set_width(name, 104);
        lv_label_set_long_mode(name, LV_LABEL_LONG_DOT);

        lv_obj_t* slider = makeSlider(row, 100);
        lv_obj_set_height(slider, 22);
        lv_obj_set_flex_grow(slider, 1);           // займає весь вільний простір
        lv_obj_add_event_cb(slider, onAppSlider, LV_EVENT_PRESSED, (void*)(intptr_t)i);
        lv_obj_add_event_cb(slider, onAppSlider, LV_EVENT_PRESSING, (void*)(intptr_t)i);
        lv_obj_add_event_cb(slider, onAppSlider, LV_EVENT_VALUE_CHANGED, (void*)(intptr_t)i);
        lv_obj_add_event_cb(slider, onAppSlider, LV_EVENT_RELEASED, (void*)(intptr_t)i);
        lv_obj_add_event_cb(slider, onAppSlider, LV_EVENT_PRESS_LOST, (void*)(intptr_t)i);

        lv_obj_t* mute = lv_btn_create(row);
        lv_obj_set_size(mute, 52, 44);             // фіксована ширина
        lv_obj_set_style_bg_color(mute, lv_color_hex(COL_PANEL_HI), 0);
        lv_obj_set_style_radius(mute, 8, 0);
        lv_obj_set_style_shadow_width(mute, 0, 0);
        lv_obj_add_flag(mute, LV_OBJ_FLAG_CHECKABLE);
        lv_obj_add_event_cb(mute, onAppMute, LV_EVENT_VALUE_CHANGED, (void*)(intptr_t)i);

        lv_obj_t* muteLabel = lv_label_create(mute);
        lv_obj_set_style_text_font(muteLabel, &lv_font_ui_20, 0);
        lv_obj_set_style_text_color(muteLabel, lv_color_hex(COL_TEXT), 0);
        lv_label_set_text(muteLabel, "M");
        lv_obj_center(muteLabel);

        s_appRows[i] = row;
        s_appName[i] = name;
        s_appSlider[i] = slider;
        s_appMute[i] = mute;
        s_appRowName[i][0] = '\0';
    }

    s_appEmptyLabel = makeLabel(list, &lv_font_ui_14, COL_TEXT_DIM);
    lv_label_set_text(s_appEmptyLabel, "Немає активних програм зі звуком");

    s_screen[SCR_AUDIO] = scr;
}

static void buildMedia()
{
    lv_obj_t* scr = makeScreen(s_root);

    // Обкладинка 80x80 зліва, текст праворуч: так само, як у формі ПК.
    lv_obj_t* artPanel = lv_obj_create(scr);
    lv_obj_set_size(artPanel, 96, 96);
    lv_obj_set_pos(artPanel, 0, 0);
    stylePanel(artPanel);
    lv_obj_set_style_bg_color(artPanel, lv_color_hex(COL_PANEL_HI), 0);
    lv_obj_set_style_pad_all(artPanel, 8, 0);

    // Заглушка — світліша панель під картинкою: коли обкладинки немає,
    // саме зображення приховане і видно цей фон.
    s_mediaArt = lv_img_create(artPanel);
    lv_obj_set_size(s_mediaArt, ART_SIZE, ART_SIZE);
    lv_obj_center(s_mediaArt);
    lv_obj_add_flag(s_mediaArt, LV_OBJ_FLAG_HIDDEN);

    lv_obj_t* panel = lv_obj_create(scr);
    lv_obj_set_size(panel, SCREEN_W - 16 - 104, 96);
    lv_obj_set_pos(panel, 104, 0);
    stylePanel(panel);

    s_mediaTitle = makeLabel(panel, &lv_font_ui_20, COL_TEXT);
    lv_obj_set_width(s_mediaTitle, SCREEN_W - 16 - 104 - 16);
    lv_label_set_long_mode(s_mediaTitle, LV_LABEL_LONG_SCROLL_CIRCULAR);
    lv_label_set_text(s_mediaTitle, "Немає треку");
    lv_obj_set_pos(s_mediaTitle, 0, 4);

    s_mediaArtist = makeLabel(panel, &lv_font_ui_14, COL_TEXT_DIM);
    lv_obj_set_width(s_mediaArtist, SCREEN_W - 16 - 104 - 16);
    lv_label_set_long_mode(s_mediaArtist, LV_LABEL_LONG_DOT);
    lv_label_set_text(s_mediaArtist, "");
    lv_obj_set_pos(s_mediaArtist, 0, 34);

    s_mediaState = makeLabel(panel, &lv_font_ui_14, COL_OK);
    lv_label_set_text(s_mediaState, "СТОП");
    lv_obj_set_pos(s_mediaState, 0, 58);

    const int32_t btnW = (SCREEN_W - 16 - 16) / 3;
    const int32_t btnY = 106;

    lv_obj_t* prev = makeButton(scr, "< ПОПЕР", &lv_font_ui_20, COL_PANEL, 72);
    lv_obj_set_width(prev, btnW);
    lv_obj_set_pos(prev, 0, btnY);
    lv_obj_add_event_cb(prev, onMediaClicked, LV_EVENT_CLICKED, (void*)"prev");

    lv_obj_t* toggle = makeButton(scr, "ПУСК", &lv_font_ui_28, COL_ACCENT, 72);
    lv_obj_set_width(toggle, btnW);
    lv_obj_set_pos(toggle, btnW + 8, btnY);
    lv_obj_add_event_cb(toggle, onMediaClicked, LV_EVENT_CLICKED, (void*)"toggle");
    // Підпис змінюється за станом відтворення в refreshMedia().
    s_mediaToggleLabel = lv_obj_get_child(toggle, 0);

    lv_obj_t* next = makeButton(scr, "ДАЛІ >", &lv_font_ui_20, COL_PANEL, 72);
    lv_obj_set_width(next, btnW);
    lv_obj_set_pos(next, (btnW + 8) * 2, btnY);
    lv_obj_add_event_cb(next, onMediaClicked, LV_EVENT_CLICKED, (void*)"next");

    s_screen[SCR_MEDIA] = scr;
}

static void onConfirmYes(lv_event_t* e)
{
    const char* action = (const char*)lv_event_get_user_data(e);
    g_link.sendSystem(action);
    logf("[UI] sys(confirm)=%s", action);

    closeConfirm();
}

// Власне вікно підтвердження замість lv_msgbox: у LVGL 8.3 немає
// lv_btnmatrix_get_btn, а кнопки потрібні великі, під палець.
static lv_obj_t* s_confirmBox = nullptr;

static void closeConfirm()
{
    if (s_confirmBox != nullptr)
    {
        // Колбек викликається зсередини цього ж обʼєкта: синхронне видалення
        // впаде на використанні звільненої памʼяті.
        lv_obj_del_async(s_confirmBox);
        s_confirmBox = nullptr;
    }
}

static void showConfirm(const char* title, const char* text, const char* action)
{
    closeConfirm();

    lv_obj_t* box = lv_obj_create(lv_scr_act());
    s_confirmBox = box;
    lv_obj_set_size(box, 380, 200);
    lv_obj_center(box);
    lv_obj_set_style_bg_color(box, lv_color_hex(COL_PANEL), 0);
    lv_obj_set_style_border_width(box, 2, 0);
    lv_obj_set_style_border_color(box, lv_color_hex(COL_ACCENT), 0);
    lv_obj_set_style_radius(box, 12, 0);
    lv_obj_set_style_pad_all(box, 12, 0);
    lv_obj_clear_flag(box, LV_OBJ_FLAG_SCROLLABLE);

    lv_obj_t* caption = makeLabel(box, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(caption, title);
    lv_obj_set_pos(caption, 0, 0);

    lv_obj_t* message = makeLabel(box, &lv_font_ui_14, COL_TEXT_DIM);
    lv_obj_set_pos(message, 0, 30);
    lv_label_set_text(message, text);

    const int32_t btnW = 168;
    const int32_t btnH = 72;

    lv_obj_t* no = makeButton(box, "СКАСУВАТИ", &lv_font_ui_20, COL_PANEL_HI, btnH);
    lv_obj_set_width(no, btnW);
    lv_obj_set_pos(no, 0, 88);
    lv_obj_add_event_cb(no, onConfirmNo, LV_EVENT_CLICKED, nullptr);

    lv_obj_t* yes = makeButton(box, "ТАК", &lv_font_ui_20, COL_DANGER, btnH);
    lv_obj_set_width(yes, btnW);
    lv_obj_set_pos(yes, btnW + 12, 88);
    lv_obj_add_event_cb(yes, onConfirmYes, LV_EVENT_CLICKED, (void*)action);
}

static void onSleepClicked(lv_event_t* e)
{
    showConfirm("Сон", "Перевести ПК у сон?", "sleep");
}

static void onShutdownClicked(lv_event_t* e)
{
    showConfirm("Вимкнення", "Вимкнути ПК?", "shutdown");
}

static void buildSystem()
{
    lv_obj_t* scr = makeScreen(s_root);

    const int32_t btnW = (SCREEN_W - 16 - 8) / 2;
    const int32_t btnH = 62;

    lv_obj_t* lock = makeButton(scr, "ЗАБЛОКУВАТИ", &lv_font_ui_20, COL_PANEL, btnH);
    lv_obj_set_width(lock, btnW);
    lv_obj_set_pos(lock, 0, 0);
    lv_obj_add_event_cb(lock, onSystemClicked, LV_EVENT_CLICKED, (void*)"lock");

    lv_obj_t* screenOff = makeButton(scr, "ВИМК. ЕКРАН", &lv_font_ui_20, COL_PANEL, btnH);
    lv_obj_set_width(screenOff, btnW);
    lv_obj_set_pos(screenOff, btnW + 8, 0);
    lv_obj_add_event_cb(screenOff, onSystemClicked, LV_EVENT_CLICKED, (void*)"screenoff");

    lv_obj_t* sleep = makeButton(scr, "СОН", &lv_font_ui_20, COL_WARN, btnH);
    lv_obj_set_width(sleep, btnW);
    lv_obj_set_pos(sleep, 0, btnH + 8);
    lv_obj_add_event_cb(sleep, onSleepClicked, LV_EVENT_CLICKED, nullptr);

    lv_obj_t* shutdown = makeButton(scr, "ВИМКНУТИ", &lv_font_ui_20, COL_DANGER, btnH);
    lv_obj_set_width(shutdown, btnW);
    lv_obj_set_pos(shutdown, btnW + 8, btnH + 8);
    lv_obj_add_event_cb(shutdown, onShutdownClicked, LV_EVENT_CLICKED, nullptr);

    lv_obj_t* brightPanel = lv_obj_create(scr);
    lv_obj_set_size(brightPanel, SCREEN_W - 16, 54);
    lv_obj_set_pos(brightPanel, 0, (btnH + 8) * 2 + 6);
    stylePanel(brightPanel);
    lv_obj_set_style_pad_all(brightPanel, 4, 0);

    s_brightLabel = makeLabel(brightPanel, &lv_font_ui_20, COL_TEXT);
    lv_label_set_text(s_brightLabel, "50%");
    lv_obj_set_pos(s_brightLabel, 0, 4);

    s_brightSlider = makeSlider(brightPanel, SCREEN_W - 16 - 8 - 80);
    lv_obj_set_pos(s_brightSlider, 72, 6);
    lv_slider_set_value(s_brightSlider, 50, LV_ANIM_OFF);
    lv_obj_add_event_cb(s_brightSlider, onBrightness, LV_EVENT_VALUE_CHANGED, nullptr);
    lv_obj_add_event_cb(s_brightSlider, onBrightness, LV_EVENT_RELEASED, nullptr);

    // Лічильники обміну: раніше жили у статус-барі, тепер тут.
    s_systemCounters = makeLabel(scr, &lv_font_ui_14, COL_TEXT_DIM);
    lv_label_set_text(s_systemCounters, "tx 0 / rx 0");
    lv_obj_set_pos(s_systemCounters, 0, (btnH + 8) * 2 + 66);

    s_screen[SCR_SYSTEM] = scr;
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
    lv_obj_clear_flag(s_offlineOverlay, LV_OBJ_FLAG_CLICKABLE);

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

    char text[8];

    bool havePcTime = (strlen(s_snap.tele.time) >= 4) &&
                      (s_snap.tele.time[2] == ':');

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
        }
        else
        {
            setLabelIfChanged(s_statusPc, "PC OFFLINE");
            lv_obj_set_style_text_color(s_statusPc, lv_color_hex(COL_DANGER), 0);
        }
    }

    // «PC ONLINE» і профіль раніше злипалися в одне слово: додаємо
    // явний роздільник. Шрифт 14 для профілю, бо назва довга.
    if (s_snap.profile[0] != '\0')
    {
        // Буфер із запасом: профіль до 64 байт UTF-8 плюс 13 байт префікса.
        // snprintf може обрізати посеред символу, тому копіюємо через
        // copyUtf8, яка відступає на межу кодування.
        char text[PROFILE_LEN + 32];
        char label[PROFILE_LEN + 1];
        copyUtf8(label, sizeof(label), s_snap.profile);
        snprintf(text, sizeof(text), "| профіль: %s", label);
        setLabelIfChanged(s_statusProfile, text);
    }
    else
    {
        setLabelIfChanged(s_statusProfile, "");
    }

    // Годинник: час із ПК, між пакетами tele хвилини рахуються локально.
    refreshClock();

    // Лічильники обміну — унизу вкладки «Система».
    if (s_systemCounters != nullptr)
    {
        char link[48];
        snprintf(link, sizeof(link), "tx %lu / rx %lu",
                 (unsigned long)g_link.txCount(), (unsigned long)g_link.rxCount());
        setLabelIfChanged(s_systemCounters, link);
    }

    if (s_snap.pcOnline)
    {
        lv_obj_add_flag(s_offlineOverlay, LV_OBJ_FLAG_HIDDEN);
    }
    else
    {
        lv_obj_clear_flag(s_offlineOverlay, LV_OBJ_FLAG_HIDDEN);
    }
}

// Застосовує ігровий вигляд за профілем і повертає попередню вкладку
// після виходу з гри. Викликається з tick() до refreshStatus/refreshDashboard.
static void applyProfileSwitch()
{
    if (s_snap.profileTag[0] == '\0')
    {
        return;
    }

    bool changed = (strcmp(s_lastProfileTag, s_snap.profileTag) != 0);
    if (!changed)
    {
        return;
    }

    copyUtf8(s_lastProfileTag, sizeof(s_lastProfileTag), s_snap.profileTag);
    bool isGame = (strcmp(s_snap.profileTag, "game") == 0);

    if (isGame && s_snap.autoSwitch)
    {
        if (!s_autoSwitched)
        {
            s_tabBeforeGame = s_active;
        }

        s_autoSwitched = true;
        s_gameViewActive = true;

        if (s_dashGame != nullptr)
        {
            lv_obj_clear_flag(s_dashGame, LV_OBJ_FLAG_HIDDEN);
        }

        if (s_active != SCR_DASHBOARD)
        {
            activateTab(SCR_DASHBOARD, true);
        }
        else
        {
            refreshDashboard();
        }

        logLn("[UI] автоперемикання: ігровий вигляд");
        return;
    }

    if (s_gameViewActive)
    {
        s_gameViewActive = false;

        if (s_dashGame != nullptr)
        {
            lv_obj_add_flag(s_dashGame, LV_OBJ_FLAG_HIDDEN);
        }

        if (s_autoSwitched)
        {
            s_autoSwitched = false;

            if (s_active != s_tabBeforeGame)
            {
                activateTab(s_tabBeforeGame, true);
            }
            else
            {
                refreshDashboard();
            }
        }

        logLn("[UI] автоперемикання: вихід з ігрового вигляду");
    }
}

static void refreshGameView()
{
    if (s_dashGame == nullptr || !s_gameViewActive)
    {
        return;
    }

    if (s_snap.tele.valid)
    {
        const TelemetryView& t = s_snap.tele;
        // #RRGGBB і "#" додають 9 символів на температуру.
        char text[96];

        lv_bar_set_value(s_gameGpuBar, t.gpuLoad, LV_ANIM_OFF);

        // Колір — тільки на фрагменті температури, решта рядка
        // залишається звичайним кольором тексту.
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

        setLabelIfChanged(s_gameGpuValue, text);
    }

    if (s_snap.net.valid)
    {
        const NetworkView& n = s_snap.net;
        char text[96];

        if (n.ping >= 0)
        {
            snprintf(text, sizeof(text), "ping %d мс", n.ping);
        }
        else
        {
            snprintf(text, sizeof(text), "ping N/A");
        }
        setLabelIfChanged(s_gamePingValue, text);

        if (n.ip[0] != '\0')
        {
            if (n.country[0] != '\0')
            {
                snprintf(text, sizeof(text), "%s | %s", n.ip, n.country);
            }
            else
            {
                snprintf(text, sizeof(text), "%s", n.ip);
            }
        }
        else
        {
            snprintf(text, sizeof(text), "сервер: --");
        }
        setLabelIfChanged(s_gameServerValue, text);

        // ASCII-роздільники: "·" та стрілки відсутні у шрифті 14.
        if (n.app[0] != '\0')
        {
            snprintf(text, sizeof(text), "%s | DL:%.1f UL:%.1f МБ/с",
                     n.app, (double)n.downloadMBps, (double)n.uploadMBps);
        }
        else
        {
            snprintf(text, sizeof(text), "DL:%.1f UL:%.1f МБ/с",
                     (double)n.downloadMBps, (double)n.uploadMBps);
        }
        setLabelIfChanged(s_gameInfoValue, text);
    }
}

static void refreshDashboard()
{
    // В ігровому вигляді звичайні рядки приховані: оновлюємо лише
    // великі показники, інакше LVGL перемальовує невидиме.
    if (s_gameViewActive)
    {
        refreshGameView();
        return;
    }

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

static void refreshAudio()
{
    if (!s_snap.audio.valid)
    {
        return;
    }

    // Не рухаємо повзунок, поки користувач тягне його пальцем.
    if (!g_link.echoSuppressed())
    {
        s_syncing = true;
        lv_slider_set_value(s_masterSlider, s_snap.audio.volume, LV_ANIM_OFF);
        char text[16];
        snprintf(text, sizeof(text), "%d%%", s_snap.audio.volume);
        lv_label_set_text(s_masterLabel, text);
        s_syncing = false;
    }

    if (s_snap.audio.muted)
    {
        lv_obj_add_state(s_muteBtn, LV_STATE_CHECKED);
    }
    else
    {
        lv_obj_clear_state(s_muteBtn, LV_STATE_CHECKED);
    }

    if (s_snap.audio.micMuted)
    {
        lv_obj_add_state(s_micBtn, LV_STATE_CHECKED);
    }
    else
    {
        lv_obj_clear_state(s_micBtn, LV_STATE_CHECKED);
    }

    for (int i = 0; i < MAX_APPS; ++i)
    {
        if (i < s_snap.appCount)
        {
            lv_obj_clear_flag(s_appRows[i], LV_OBJ_FLAG_HIDDEN);

            char name[NAME_LEN + 1];
            copyUtf8(name, sizeof(name), s_snap.apps[i].name);
            lv_label_set_text(s_appName[i], name);
            copyUtf8(s_appRowName[i], sizeof(s_appRowName[i]), name);

            if (!g_link.echoSuppressed())
            {
                s_syncing = true;
                lv_slider_set_value(s_appSlider[i], s_snap.apps[i].volume, LV_ANIM_OFF);
                s_syncing = false;
            }

            if (s_snap.apps[i].muted)
            {
                lv_obj_add_state(s_appMute[i], LV_STATE_CHECKED);
            }
            else
            {
                lv_obj_clear_state(s_appMute[i], LV_STATE_CHECKED);
            }
        }
        else
        {
            lv_obj_add_flag(s_appRows[i], LV_OBJ_FLAG_HIDDEN);
        }
    }

    if (s_snap.appCount == 0)
    {
        lv_obj_clear_flag(s_appEmptyLabel, LV_OBJ_FLAG_HIDDEN);
    }
    else
    {
        lv_obj_add_flag(s_appEmptyLabel, LV_OBJ_FLAG_HIDDEN);
    }
}

// Обкладинка: показуємо лише повністю прийняте зображення з тим самим
// номером, що прийшов у media. Недописана обкладинка не потрапляє на екран.
static void refreshAlbumArt()
{
    if (s_mediaArt == nullptr || s_artPixels == nullptr)
    {
        return;
    }

    int artId = s_snap.media.artId;

    if (artId <= 0 && s_artShown != 0)
    {
        // ПК явно повідомив, що обкладинки немає: ховаємо зображення.
        lv_obj_add_flag(s_mediaArt, LV_OBJ_FLAG_HIDDEN);
        s_artShown = 0;
        return;
    }

    // Новий трек уже прийшов, а обкладинка ще вантажиться: попередню
    // картинку не прибираємо, інакше екран блимає порожнім квадратом.
    if (artId <= 0 || s_snap.artReady != artId)
    {
        return;
    }

    if (s_artShown == artId)
    {
        return;
    }

    if (!g_state.copyArtPixels(artId, s_artPixels, ART_RAW_BYTES))
    {
        return;
    }

    s_artDsc.header.cf = LV_IMG_CF_TRUE_COLOR;
    s_artDsc.header.always_zero = 0;
    s_artDsc.header.reserved = 0;
    s_artDsc.header.w = ART_SIZE;
    s_artDsc.header.h = ART_SIZE;
    s_artDsc.data_size = (uint32_t)ART_RAW_BYTES;
    s_artDsc.data = s_artPixels;

    lv_img_set_src(s_mediaArt, &s_artDsc);
    lv_obj_clear_flag(s_mediaArt, LV_OBJ_FLAG_HIDDEN);

    s_artShown = artId;
}

static void refreshMedia()
{
    if (!s_snap.media.valid)
    {
        return;
    }

    lv_label_set_text(s_mediaTitle, s_snap.media.title[0] != '\0'
                                        ? s_snap.media.title
                                        : "Немає треку");
    lv_label_set_text(s_mediaArtist, s_snap.media.artist);

    refreshAlbumArt();

    if (s_snap.media.playing)
    {
        setLabelIfChanged(s_mediaState, "ГРАЄ");
        lv_obj_set_style_text_color(s_mediaState, lv_color_hex(COL_OK), 0);
        setLabelIfChanged(s_mediaToggleLabel, "ПАУЗА");
    }
    else
    {
        setLabelIfChanged(s_mediaState, "ПАУЗА");
        lv_obj_set_style_text_color(s_mediaState, lv_color_hex(COL_TEXT_DIM), 0);
        setLabelIfChanged(s_mediaToggleLabel, "ПУСК");
    }
}

static void refreshAll()
{
    s_syncing = true;
    refreshStatus();
    refreshDashboard();
    refreshAudio();
    refreshMedia();
    s_syncing = false;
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
    buildAudio();
    buildMedia();
    buildSystem();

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

    // Пікселі обкладинки - у PSRAM: 12.8 КБ у внутрішній RAM зайві,
    // а LVGL малює з цього буфера напряму, без копіювання.
    s_artPixels = (uint8_t*)heap_caps_malloc(ART_RAW_BYTES, MALLOC_CAP_SPIRAM);
    if (s_artPixels == nullptr)
    {
        logLn("[UI] НЕ ВДАЛОСЬ виділити буфер обкладинки в PSRAM");
    }
    else
    {
        memset(s_artPixels, 0, ART_RAW_BYTES);
    }

    buildRoot();
    s_lastRefresh = millis();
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

        // Автоперемикання за профілем робимо до оновлення віджетів:
        // воно може змінити активну вкладку.
        applyProfileSwitch();

        // Оновлюємо лише те, що зараз видно: зайві перемальовки
        // на 40 МГц SPI помітно знижують плавність.
        refreshStatus();

        switch (s_active)
        {
        case SCR_DASHBOARD:
            refreshDashboard();
            break;
        case SCR_AUDIO:
            refreshAudio();
            break;
        case SCR_MEDIA:
            refreshMedia();
            break;
        default:
            break;
        }
    }
}

void taskThunk(void* arg)
{
    (void)arg;

    // Watchdog на UI-задачі: якщо LVGL зависне, плата перезавантажиться.
    bool wdtOk = esp_task_wdt_init(30, true) == ESP_OK;
    if (wdtOk)
    {
        esp_task_wdt_add(nullptr);
    }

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
