#pragma once

#include <Arduino.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <stdarg.h>

// Розділення портів (етап 4, п. 2 плану):
//   Serial  -> нативний USB CDC, лише логи;
//   Serial0 -> UART0 (CH340, GPIO43 TX / GPIO44 RX), тут протокол з ПК.
// У протокольний порт пишемо тільки навмисні рядки протоколу.

static constexpr uint32_t PROTO_BAUD  = 921600;
static constexpr int      PIN_UART0_RX = 44;
static constexpr int      PIN_UART0_TX = 43;

// USB CDC не є потокобезпечним, а лог пишуть UI-задача, serial-задача
// і Arduino loop. Без м'ютекса рядки перемішуються.
inline SemaphoreHandle_t& logMutex()
{
    static SemaphoreHandle_t mutex = nullptr;
    if (mutex == nullptr)
    {
        mutex = xSemaphoreCreateMutex();
    }
    return mutex;
}

inline void testPortsBegin()
{
    Serial.begin(115200);

    // Збільшені апаратні буфери UART0: на 921600 бод під час парсингу JSON
    // і прийому чанків обкладинок дефолтного буфера не вистачає.
    Serial0.setRxBufferSize(4096);
    Serial0.setTxBufferSize(1024);

    Serial0.begin(PROTO_BAUD, SERIAL_8N1, PIN_UART0_RX, PIN_UART0_TX);
    delay(20);
}

inline void logLn(const char* text)
{
    SemaphoreHandle_t mutex = logMutex();
    if (mutex != nullptr)
    {
        xSemaphoreTake(mutex, portMAX_DELAY);
    }

    Serial.println(text);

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

    Serial.println(buf);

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

// Один навмисний рядок у протокольний порт: перевірка, що UART0/CH340 живі.
inline void protoProbe(const char* tag)
{
    Serial0.printf("{\"boot\":\"%s\"}\n", tag);
    Serial0.flush();
}

// Періодичне "серце" у протокольний порт (лише для тестових скетчів).
inline void protoHeartbeat(uint32_t counter)
{
    Serial0.printf("{\"hb\":%lu}\n", (unsigned long)counter);
    Serial0.flush();
}
