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
        // HWCDC::begin() створює чергу на 256 байт, якщо розмір не задано
        // заздалегідь (HWCDC.cpp), тому ставимо більший до begin():
        // tele + net разом не вміщуються у 256 байт, і зайве ISR відкидає.
        PROTO_USB_SERIAL.setRxBufferSize(2048);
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
