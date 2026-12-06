#include "UsbStorage.hpp"

#include <Arduino.h>
#include <FFat.h>
#include <esp_partition.h>
#include <string.h>
#include <wear_levelling.h>

#include "AppSerial.hpp"
#include "../installer_bat.h"

#if !ARDUINO_USB_MODE && CONFIG_TINYUSB_MSC_ENABLED
#include <USBMSC.h>

namespace
{
constexpr const char* BAT_PATH = "/Download_WorkstationControlServer.bat";

USBMSC s_msc;
wl_handle_t s_wlHandle = WL_INVALID_HANDLE;
size_t s_sectorSize = 0;
size_t s_totalBytes = 0;
uint32_t s_blockCount = 0;
bool s_ready = false;
uint8_t s_rmwBuf[CONFIG_WL_SECTOR_SIZE];

size_t expectedBatSize()
{
    size_t len = 0;
    for (size_t i = 0; INSTALLER_BAT_CONTENT[i] != '\0'; ++i)
    {
        if (INSTALLER_BAT_CONTENT[i] == '\n' && (i == 0 || INSTALLER_BAT_CONTENT[i - 1] != '\r'))
        {
            len += 2;
        }
        else
        {
            len += 1;
        }
    }
    return len;
}

bool isBatUpToDate(size_t expectedLen)
{
    if (!FFat.exists(BAT_PATH))
    {
        return false;
    }

    File file = FFat.open(BAT_PATH, FILE_READ);
    if (!file || file.isDirectory() || (size_t)file.size() != expectedLen)
    {
        if (file)
        {
            file.close();
        }
        return false;
    }

    uint8_t fileBuf[512];
    size_t bufPos = 0;
    size_t bufLen = 0;

    auto nextFileByte = [&](uint8_t* outByte) -> bool {
        if (bufPos >= bufLen)
        {
            bufLen = file.read(fileBuf, sizeof(fileBuf));
            bufPos = 0;
            if (bufLen == 0)
            {
                return false;
            }
        }
        *outByte = fileBuf[bufPos++];
        return true;
    };

    for (size_t i = 0; INSTALLER_BAT_CONTENT[i] != '\0'; ++i)
    {
        const char ch = INSTALLER_BAT_CONTENT[i];
        if (ch == '\n' && (i == 0 || INSTALLER_BAT_CONTENT[i - 1] != '\r'))
        {
            uint8_t b = 0;
            if (!nextFileByte(&b) || b != '\r')
            {
                file.close();
                return false;
            }
            if (!nextFileByte(&b) || b != '\n')
            {
                file.close();
                return false;
            }
        }
        else
        {
            uint8_t b = 0;
            if (!nextFileByte(&b) || b != (uint8_t)ch)
            {
                file.close();
                return false;
            }
        }
    }

    uint8_t extra = 0;
    const bool eofOk = !nextFileByte(&extra);
    file.close();
    return eofOk;
}

bool writeBatFile(size_t expectedLen)
{
    File file = FFat.open(BAT_PATH, FILE_WRITE);
    if (!file)
    {
        return false;
    }

    uint8_t outBuf[512];
    size_t outPos = 0;
    size_t totalWritten = 0;

    auto flushOut = [&]() -> bool {
        if (outPos == 0)
        {
            return true;
        }
        const size_t written = file.write(outBuf, outPos);
        totalWritten += written;
        const bool ok = (written == outPos);
        outPos = 0;
        return ok;
    };

    for (size_t i = 0; INSTALLER_BAT_CONTENT[i] != '\0'; ++i)
    {
        const char ch = INSTALLER_BAT_CONTENT[i];
        if (ch == '\n' && (i == 0 || INSTALLER_BAT_CONTENT[i - 1] != '\r'))
        {
            if (outPos + 2 > sizeof(outBuf) && !flushOut())
            {
                file.close();
                return false;
            }
            outBuf[outPos++] = '\r';
            outBuf[outPos++] = '\n';
        }
        else
        {
            if (outPos + 1 > sizeof(outBuf) && !flushOut())
            {
                file.close();
                return false;
            }
            outBuf[outPos++] = (uint8_t)ch;
        }
    }

    if (!flushOut())
    {
        file.close();
        return false;
    }

    file.flush();
    file.close();
    return totalWritten == expectedLen;
}

int32_t onMscRead(uint32_t lba, uint32_t offset, void* buffer, uint32_t bufsize)
{
    if (!s_ready || s_wlHandle == WL_INVALID_HANDLE || buffer == nullptr || lba >= s_blockCount)
    {
        return -1;
    }

    const size_t addr = (size_t)lba * s_sectorSize + offset;
    if (addr + bufsize > s_totalBytes)
    {
        return -1;
    }

    if (bufsize == 0)
    {
        return 0;
    }

    const esp_err_t err = wl_read(s_wlHandle, addr, buffer, bufsize);
    return (err == ESP_OK) ? (int32_t)bufsize : -1;
}

int32_t onMscWrite(uint32_t lba, uint32_t offset, uint8_t* buffer, uint32_t bufsize)
{
    if (!s_ready || s_wlHandle == WL_INVALID_HANDLE || buffer == nullptr || lba >= s_blockCount)
    {
        return -1;
    }

    const size_t addr = (size_t)lba * s_sectorSize + offset;
    if (addr + bufsize > s_totalBytes)
    {
        return -1;
    }

    if (bufsize == 0)
    {
        return 0;
    }

    // Швидкий шлях для записів, вирівняних по межах WL-сектора (4096 байт).
    if ((addr % s_sectorSize) == 0 && (bufsize % s_sectorSize) == 0)
    {
        if (wl_erase_range(s_wlHandle, addr, bufsize) != ESP_OK)
        {
            return -1;
        }
        if (wl_write(s_wlHandle, addr, buffer, bufsize) != ESP_OK)
        {
            return -1;
        }
        return (int32_t)bufsize;
    }

    // Безпечний read-modify-write для неповних записів.
    if (s_sectorSize > sizeof(s_rmwBuf))
    {
        return -1;
    }

    size_t remaining = bufsize;
    size_t curAddr = addr;
    const uint8_t* src = buffer;

    while (remaining > 0)
    {
        const size_t secBase = (curAddr / s_sectorSize) * s_sectorSize;
        const size_t inSecOffset = curAddr - secBase;
        const size_t chunk = (remaining < (s_sectorSize - inSecOffset))
                                 ? remaining
                                 : (s_sectorSize - inSecOffset);

        if (wl_read(s_wlHandle, secBase, s_rmwBuf, s_sectorSize) != ESP_OK)
        {
            return -1;
        }
        memcpy(s_rmwBuf + inSecOffset, src, chunk);
        if (wl_erase_range(s_wlHandle, secBase, s_sectorSize) != ESP_OK)
        {
            return -1;
        }
        if (wl_write(s_wlHandle, secBase, s_rmwBuf, s_sectorSize) != ESP_OK)
        {
            return -1;
        }

        curAddr += chunk;
        src += chunk;
        remaining -= chunk;
    }

    return (int32_t)bufsize;
}

bool onMscStartStop(uint8_t powerCondition, bool start, bool loadEject)
{
    (void)powerCondition;
    if (!start && loadEject)
    {
        s_msc.mediaPresent(false);
    }
    else if (start && loadEject)
    {
        s_msc.mediaPresent(true);
    }
    return true;
}
} // namespace

namespace usbStorage
{
bool begin()
{
    s_ready = false;

    if (!FFat.begin(false))
    {
        logLn("[USB] FFat.begin(false) не вдався, форматування ffat...");
        FFat.format();
        if (!FFat.begin(true))
        {
            logLn("[USB] ПОМИЛКА: не вдалося змонтувати ffat після форматування, USBMSC вимкнено");
            return false;
        }
    }

    const size_t expectedLen = expectedBatSize();
    if (!isBatUpToDate(expectedLen))
    {
        if (!writeBatFile(expectedLen))
        {
            logLn("[USB] ПОМИЛКА: не вдалося записати Download_WorkstationControlServer.bat у ffat");
            FFat.end();
            return false;
        }
    }

    FFat.end();

    const esp_partition_t* part = esp_partition_find_first(
        ESP_PARTITION_TYPE_DATA,
        ESP_PARTITION_SUBTYPE_DATA_FAT,
        FFAT_PARTITION_LABEL);
    if (part == nullptr)
    {
        return false;
    }

    if (wl_mount(part, &s_wlHandle) != ESP_OK || s_wlHandle == WL_INVALID_HANDLE)
    {
        s_wlHandle = WL_INVALID_HANDLE;
        return false;
    }

    s_sectorSize = wl_sector_size(s_wlHandle);
    s_totalBytes = wl_size(s_wlHandle);
    if (s_sectorSize == 0 || s_totalBytes < s_sectorSize)
    {
        wl_unmount(s_wlHandle);
        s_wlHandle = WL_INVALID_HANDLE;
        return false;
    }

    s_blockCount = (uint32_t)(s_totalBytes / s_sectorSize);

    s_msc.vendorID("WCS");
    s_msc.productID("WCS Installer");
    s_msc.productRevision("1.0");
    s_msc.onStartStop(onMscStartStop);
    s_msc.onRead(onMscRead);
    s_msc.onWrite(onMscWrite);
    s_msc.mediaPresent(true);

    if (!s_msc.begin(s_blockCount, (uint16_t)s_sectorSize))
    {
        wl_unmount(s_wlHandle);
        s_wlHandle = WL_INVALID_HANDLE;
        return false;
    }

    s_ready = true;
    return true;
}

bool isReady()
{
    return s_ready;
}

uint32_t blockCount()
{
    return s_blockCount;
}

uint16_t blockSize()
{
    return (uint16_t)s_sectorSize;
}
} // namespace usbStorage

#else

namespace usbStorage
{
bool begin() { return false; }
bool isReady() { return false; }
uint32_t blockCount() { return 0; }
uint16_t blockSize() { return 0; }
} // namespace usbStorage

#endif
