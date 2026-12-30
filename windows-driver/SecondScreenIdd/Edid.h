#pragma once
// Builds a minimal 128-byte EDID for one virtual 1920x1080@60 monitor.
// Manufacturer "SSD", product 0x0001, name "PadBridge".

#include <windows.h>
#include <string.h>

static const UINT kEdidSize = 128;
static BYTE g_edid[kEdidSize];

inline void BuildEdid()
{
    ZeroMemory(g_edid, sizeof(g_edid));

    // Header
    const BYTE header[8] = { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 };
    memcpy(g_edid, header, 8);

    // Manufacturer ID "SSD" (5-bit letters, big-endian) and product code (little-endian)
    g_edid[8] = 0x4E;
    g_edid[9] = 0x64;
    g_edid[10] = 0x01;
    g_edid[11] = 0x00;

    g_edid[16] = 0x01;  // week of manufacture
    g_edid[17] = 36;    // year - 1990 = 2026
    g_edid[18] = 0x01;  // EDID version 1
    g_edid[19] = 0x04;  // revision 4

    // Basic display parameters: digital, 34x19 cm, gamma 2.2, sRGB, preferred timing in first DTD
    g_edid[20] = 0x80;
    g_edid[21] = 34;
    g_edid[22] = 19;
    g_edid[23] = 0x78;
    g_edid[24] = 0x0E;

    // sRGB chromaticity
    const BYTE chroma[10] = { 0xEE, 0x91, 0xA3, 0x54, 0x4C, 0x99, 0x26, 0x0F, 0x50, 0x54 };
    memcpy(g_edid + 25, chroma, sizeof(chroma));

    // No established timings; standard timings unused (0x01 0x01)
    for (int i = 38; i < 54; i += 2) { g_edid[i] = 0x01; g_edid[i + 1] = 0x01; }

    // Descriptor 1 (bytes 54-71): detailed timing 1920x1080 @ 60 Hz, pixel clock 148.5 MHz
    BYTE* d = g_edid + 54;
    d[0] = 0x02; d[1] = 0x3A;                         // 14850 * 10 kHz, little-endian
    d[2] = 0x80;                                      // hActive low (1920)
    d[3] = 0x18;                                      // hBlank low (280)
    d[4] = (BYTE)(((1920 >> 8) << 4) | (280 >> 8));   // hActive/hBlank high nibbles
    d[5] = 0x38;                                      // vActive low (1080)
    d[6] = 0x2D;                                      // vBlank low (45)
    d[7] = (BYTE)(((1080 >> 8) << 4) | (45 >> 8));    // vActive/vBlank high nibbles
    d[8] = 0x58;                                      // hSyncOffset low (88)
    d[9] = 0x2C;                                      // hSyncPulse low (44)
    d[10] = (BYTE)((4 << 4) | 5);                     // vSyncOffset (4) / vSyncPulse (5) low nibbles
    d[11] = 0x00;                                     // high bits (all zero)
    d[12] = 0x58;                                     // image width mm low (344)
    d[13] = 0xC2;                                     // image height mm low (194)
    d[14] = (BYTE)(((344 >> 8) << 4) | (194 >> 8));
    d[15] = 0x00;                                     // h border
    d[16] = 0x00;                                     // v border
    d[17] = 0x1E;                                     // digital, separate sync, positive polarities

    // Descriptor 2 (bytes 72-89): monitor name "PadBridge" (13 bytes, newline-terminated, space-padded)
    BYTE* n = g_edid + 72;
    n[3] = 0xFC;
    memcpy(n + 5, "PadBridge\n   ", 13);

    // Descriptor 3 (bytes 90-107) and 4 (108-125): dummy descriptors
    g_edid[93] = 0x10;
    g_edid[111] = 0x10;

    g_edid[126] = 0;  // no extension blocks

    // Checksum: all 128 bytes sum to 0 mod 256
    BYTE sum = 0;
    for (UINT i = 0; i < 127; i++) sum = (BYTE)(sum + g_edid[i]);
    g_edid[127] = (BYTE)(0 - sum);
}
