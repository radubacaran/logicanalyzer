#include "LogicAnalyzer_Board_Settings.h"
#ifndef __ANALYZER_STREAM__
#define __ANALYZER_STREAM__

//Continuous USB streaming (see docs/STREAMING_PROTOCOL.md)

//Sustained payload throughput measured on a Pico W (USB full speed) with ~15% margin
#define STREAM_MAX_BYTES 850000
//Highest accepted sample rate (1 channel at STREAM_MAX_BYTES)
#define STREAM_MAX_FREQ (STREAM_MAX_BYTES * 8)
//Lowest sample rate reachable with the PIO divider (sys / (32 * 65536) ~= 95 Hz)
#define STREAM_MIN_FREQ 100

typedef struct __attribute__((packed)) _STREAM_REQUEST
{
    uint8_t firstChannel;
    uint8_t channelCount;
    uint32_t frequency;
    uint8_t source;

} STREAM_REQUEST;

typedef enum
{
    STREAM_OK = 0,
    STREAM_ERR_PARAMS,
    STREAM_ERR_FREQ,
    STREAM_ERR_BUSY

} STREAM_RESULT;

//Validates the request and prepares (but does not start) the PIO/DMA pipeline
STREAM_RESULT StreamPrepare(const STREAM_REQUEST* request);

//Starts sampling and runs the streaming loop on core0 until the host stops it, an overflow happens
//or the host disconnects. idleHook (may be NULL) is called periodically to keep other subsystems alive.
void StreamRun(void (*idleHook)(void));

#endif
