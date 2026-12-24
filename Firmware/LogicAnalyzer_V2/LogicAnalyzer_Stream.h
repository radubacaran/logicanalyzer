#include "LogicAnalyzer_Board_Settings.h"
#ifndef __ANALYZER_STREAM__
#define __ANALYZER_STREAM__

//Continuous USB streaming (see docs/STREAMING_PROTOCOL.md)

//Sustained payload throughput: 710000 B/s measured on a Pico W (WiFi build, USB full speed behind hubs,
//60 s runs with zero errors at every channel count; 720000 B/s overflowed). Reported with ~15% margin.
#define STREAM_MAX_BYTES 600000
//Highest sustainable sample rate reported to the host (1 channel at STREAM_MAX_BYTES)
#define STREAM_MAX_FREQ (STREAM_MAX_BYTES * 8)
//Highest sample rate accepted (above STREAM_MAX_FREQ the stream ends with an overflow once the ring fills;
//faster host links may sustain more than the reported value)
#define STREAM_HARD_MAX_FREQ 20000000
//Lowest sample rate reachable with the PIO divider (sys / (32 * 65535) ~= 95 Hz)
#define STREAM_MIN_FREQ 100

//RLE mode is limited by records/s, not samples/s: 177500 records/s (710 KB/s) sustained for 60 s, 180000
//overflowed (Pico W, dense test pattern). The sparse test pattern (32.5 samples per run on average) therefore
//sustains ~5.5 MS/s; at the 22.2 MS/s maximum it overflows cleanly after the ring fills.
//Cycles per sample of the RLE program (every path of the program takes exactly T cycles, T >= this)
#if PICO_RP2350
    #define STREAM_RLE_MIN_T 8 //UNTESTED on hardware (uses MOV y, PINS masked by IN_COUNT)
#else
    #define STREAM_RLE_MIN_T 9
#endif

typedef struct __attribute__((packed)) _STREAM_REQUEST
{
    uint8_t firstChannel;
    uint8_t channelCount;
    uint32_t frequency;
    uint8_t source; //0 = pins, 1 = counter (raw only), 2 = sparse test pattern, 3 = dense test pattern
    uint8_t mode;   //0 = raw, 1 = RLE (a 7-byte request means raw)

} STREAM_REQUEST;

typedef enum
{
    STREAM_OK = 0,
    STREAM_ERR_PARAMS,
    STREAM_ERR_FREQ,
    STREAM_ERR_BUSY,
    STREAM_ERR_MODE

} STREAM_RESULT;

//Highest sample rate accepted in RLE mode (sys clock / STREAM_RLE_MIN_T)
uint32_t StreamRleMaxFreq(void);

//Validates the request and prepares (but does not start) the PIO/DMA pipeline
STREAM_RESULT StreamPrepare(const STREAM_REQUEST* request);

//Starts sampling and runs the streaming loop on core0 until the host stops it, an overflow happens
//or the host disconnects. idleHook (may be NULL) is called periodically to keep other subsystems alive.
void StreamRun(void (*idleHook)(void));

#endif
