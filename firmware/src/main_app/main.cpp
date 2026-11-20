// Прошивка етапу 5: інтерфейс LVGL з чотирма вкладками, керування ПК.
//
// Розподіл задач:
//   ядро 0 - serial (rx/tx протоколу), тут же Arduino loop;
//   ядро 1 - LVGL (lv_timer_handler кожні 5 мс) і watchdog.
//
// Пороги: Serial (USB CDC) - логи, Serial0 (UART0/CH340) - протокол.

#include <Arduino.h>
#include <esp_task_wdt.h>

#include "AppSerial.hpp"
#include "AppState.hpp"
#include "Display.hpp"
#include "SerialLink.hpp"
#include "Ui.hpp"

// WDT керується з UI-задачі, тому заголовок потрібен саме там.

AppState g_state;

void setup()
{
    testPortsBegin();
    logLn("[APP] старт прошивки 0.2.0 (етап 5)");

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
