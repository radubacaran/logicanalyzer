//Continuous USB streaming for the LogicAnalyzer (protocol in docs/STREAMING_PROTOCOL.md)
//
//Data path: a PIO state machine samples N consecutive pins (or an internal counter) and autopushes 32-bit words.
//Two chained DMA channels move those words into the capture buffer, used as a ring split in two halves; each
//channel fills one half and triggers the other one, and a DMA IRQ rewinds the finished channel's write address.
//Core0 only copies finished ring data into framed packets and pushes them to the TinyUSB CDC FIFO.

#include "LogicAnalyzer_Board_Settings.h"
#include "LogicAnalyzer_Stream.h"
#include "LogicAnalyzer_Capture.h"
#include <string.h>
#include "pico/stdlib.h"
#include "hardware/pio.h"
#include "hardware/pio_instructions.h"
#include "hardware/dma.h"
#include "hardware/irq.h"
#include "hardware/clocks.h"
#include "hardware/gpio.h"
#include "tusb.h"

extern const uint8_t pinMap[];

#define STREAM_PIO pio0
#define RING_SIZE CAPTURE_BUFFER_SIZE
#define HALF_SIZE (RING_SIZE / 2)
#define HALF_WORDS (HALF_SIZE / 4)
#define MAX_PAYLOAD 4096
#define HEADER_SIZE 8
//Stop sampling when the unsent data comes this close to the ring size (keeps all ring data valid)
#define OVERFLOW_GUARD 8192
//Low rate: flush a partial packet when data has waited this long
#define FLUSH_INTERVAL_US 20000

#define PKT_DATA 1
#define PKT_END 2

#define END_HOST_STOP 0
#define END_OVERFLOW 1
#define END_INTERNAL 2

static uint8_t* ring;
static int smStream = -1;
static int offStream = -1;
static int dmaA = -1;
static int dmaB = -1;
static volatile uint32_t halvesDone;

static uint8_t streamFirstPin;
static uint8_t streamPinCount;
static uint8_t streamSource;

static uint16_t programInstr[3];
static struct pio_program streamProgram = { .instructions = programInstr, .length = 1, .origin = -1 };
static pio_sm_config smConfig;

static uint8_t packet[HEADER_SIZE + MAX_PAYLOAD] __attribute__((aligned(4)));
static uint16_t seq;

static void __not_in_flash_func(stream_dma_irq)()
{
    uint32_t status = dma_hw->ints1;

    if(status & (1u << dmaA))
    {
        dma_hw->ints1 = 1u << dmaA;
        dma_channel_set_write_addr(dmaA, ring, false);
        halvesDone++;
    }

    if(status & (1u << dmaB))
    {
        dma_hw->ints1 = 1u << dmaB;
        dma_channel_set_write_addr(dmaB, ring + HALF_SIZE, false);
        halvesDone++;
    }
}

//Bytes written into the ring since start (monotonic). Never over-estimates the data really written.
static uint64_t produced_bytes(bool exact)
{
    for(;;)
    {
        uint32_t h = halvesDone;
        int ch = (h & 1) ? dmaB : dmaA;
        uint32_t remaining = dma_hw->ch[ch].transfer_count;

        if(h != halvesDone)
            continue;

        uint64_t pos = (uint64_t)h * HALF_SIZE;

        if(remaining == 0) //Finished, IRQ still pending
            pos += HALF_SIZE;
        else
            pos += (uint64_t)(HALF_WORDS - remaining) * 4;

        //While running, a transfer may be counted before its write lands, back off one word
        if(!exact && pos >= 4)
            pos -= 4;

        return pos;
    }
}

static void release_resources()
{
    if(smStream >= 0)
    {
        pio_sm_set_enabled(STREAM_PIO, smStream, false);
    }

    if(dmaA >= 0 && dmaB >= 0)
    {
        //Break the chain first so an abort cannot retrigger the other channel
        hw_clear_bits(&dma_hw->ch[dmaA].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);
        hw_clear_bits(&dma_hw->ch[dmaB].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);
        dma_channel_abort(dmaA);
        dma_channel_abort(dmaB);
        dma_channel_set_irq1_enabled(dmaA, false);
        dma_channel_set_irq1_enabled(dmaB, false);
        dma_hw->ints1 = (1u << dmaA) | (1u << dmaB);
        irq_remove_handler(DMA_IRQ_1, stream_dma_irq);
        if(!irq_has_shared_handler(DMA_IRQ_1))
            irq_set_enabled(DMA_IRQ_1, false);
    }

    if(dmaA >= 0)
        dma_channel_unclaim(dmaA);
    if(dmaB >= 0)
        dma_channel_unclaim(dmaB);

    dmaA = dmaB = -1;

    if(smStream >= 0)
    {
        pio_sm_clear_fifos(STREAM_PIO, smStream);
        pio_sm_unclaim(STREAM_PIO, smStream);
    }

    if(offStream >= 0)
        pio_remove_program(STREAM_PIO, &streamProgram, offStream);

    if(streamSource == 0)
    {
        for(int i = 0; i < streamPinCount; i++)
            gpio_deinit(streamFirstPin + i);
    }

    smStream = -1;
    offStream = -1;
}

STREAM_RESULT StreamPrepare(const STREAM_REQUEST* request)
{
    uint8_t first = request->firstChannel;
    uint8_t count = request->channelCount;
    uint32_t freq = request->frequency;

    if(count != 1 && count != 2 && count != 4 && count != 8 && count != 16)
        return STREAM_ERR_PARAMS;

    if(request->source > 1)
        return STREAM_ERR_PARAMS;

    if(first + count > MAX_CHANNELS)
        return STREAM_ERR_PARAMS;

    //PIO "in pins" reads consecutive GPIOs, the channel block must map to consecutive pins
    if(pinMap[first + count - 1] - pinMap[first] != count - 1)
        return STREAM_ERR_PARAMS;

    if(freq < STREAM_MIN_FREQ || freq > STREAM_HARD_MAX_FREQ)
        return STREAM_ERR_FREQ;

    //Choose cycles per sample (3..32) and an 8.8 divider that best match the requested rate
    uint64_t sys256 = (uint64_t)clock_get_hz(clk_sys) * 256;
    uint32_t bestT = 0, bestDiv = 0;
    uint64_t bestErr = UINT64_MAX;

    for(uint32_t t = 3; t <= 32; t++)
    {
        uint64_t den = (uint64_t)freq * t;
        uint64_t div = (sys256 + den / 2) / den;

        if(div < 256 || div > (65535u * 256 + 255))
            continue;

        uint64_t got = div * den;
        uint64_t err = got > sys256 ? got - sys256 : sys256 - got;

        if(err < bestErr)
        {
            bestErr = err;
            bestT = t;
            bestDiv = (uint32_t)div;
        }
    }

    if(!bestT)
        return STREAM_ERR_FREQ;

    streamFirstPin = pinMap[first];
    streamPinCount = count;
    streamSource = request->source;

    //Build the program. Both variants take exactly bestT PIO cycles per sample.
    if(streamSource == 0)
    {
        // in pins, N [T-1]
        programInstr[0] = pio_encode_in(pio_pins, count) | pio_encode_delay(bestT - 1);
        streamProgram.length = 1;
    }
    else
    {
        // mov y, ~x [T-3] ; in y, N ; jmp x-- 0   (~x increments by one per sample)
        programInstr[0] = pio_encode_mov_not(pio_y, pio_x) | pio_encode_delay(bestT - 3);
        programInstr[1] = pio_encode_in(pio_y, count);
        programInstr[2] = pio_encode_jmp_x_dec(0);
        streamProgram.length = 3;
    }

    if(!pio_can_add_program(STREAM_PIO, &streamProgram))
        return STREAM_ERR_BUSY;

    smStream = pio_claim_unused_sm(STREAM_PIO, false);

    if(smStream < 0)
        return STREAM_ERR_BUSY;

    //Relocation patches jmp targets, the program is relocatable
    offStream = pio_add_program(STREAM_PIO, &streamProgram);

    dmaA = dma_claim_unused_channel(false);
    dmaB = dma_claim_unused_channel(false);

    if(dmaA < 0 || dmaB < 0)
    {
        release_resources();
        return STREAM_ERR_BUSY;
    }

    if(streamSource == 0)
    {
        for(int i = 0; i < count; i++)
            pio_gpio_init(STREAM_PIO, streamFirstPin + i);

        pio_sm_set_consecutive_pindirs(STREAM_PIO, smStream, streamFirstPin, count, false);
    }

    smConfig = pio_get_default_sm_config();
    sm_config_set_wrap(&smConfig, offStream, offStream + streamProgram.length - 1);
    sm_config_set_in_pins(&smConfig, streamFirstPin);
    sm_config_set_in_shift(&smConfig, true, true, 32); //Shift right: earliest sample ends in the LSBs
    sm_config_set_fifo_join(&smConfig, PIO_FIFO_JOIN_RX);
    sm_config_set_clkdiv_int_frac8(&smConfig, bestDiv >> 8, bestDiv & 0xFF);

    pio_sm_set_enabled(STREAM_PIO, smStream, false);
    pio_sm_init(STREAM_PIO, smStream, offStream, &smConfig);

    //Counter starts at ~0xFFFFFFFF = 0 so the first test sample is zero
    pio_sm_exec(STREAM_PIO, smStream, pio_encode_mov_not(pio_x, pio_null));

    ring = GetCaptureBufferRaw();

    dma_channel_config cfgA = dma_channel_get_default_config(dmaA);
    channel_config_set_transfer_data_size(&cfgA, DMA_SIZE_32);
    channel_config_set_read_increment(&cfgA, false);
    channel_config_set_write_increment(&cfgA, true);
    channel_config_set_dreq(&cfgA, pio_get_dreq(STREAM_PIO, smStream, false));
    channel_config_set_chain_to(&cfgA, dmaB);

    dma_channel_config cfgB = cfgA;
    channel_config_set_chain_to(&cfgB, dmaA);

    halvesDone = 0;
    dma_hw->ints1 = (1u << dmaA) | (1u << dmaB);
    irq_add_shared_handler(DMA_IRQ_1, stream_dma_irq, PICO_SHARED_IRQ_HANDLER_HIGHEST_ORDER_PRIORITY);
    irq_set_enabled(DMA_IRQ_1, true);
    dma_channel_set_irq1_enabled(dmaA, true);
    dma_channel_set_irq1_enabled(dmaB, true);

    dma_channel_configure(dmaB, &cfgB, ring + HALF_SIZE, &STREAM_PIO->rxf[smStream], HALF_WORDS, false);
    dma_channel_configure(dmaA, &cfgA, ring, &STREAM_PIO->rxf[smStream], HALF_WORDS, true);

    seq = 0;

    return STREAM_OK;
}

static void put_header(uint8_t type, uint8_t flags, uint16_t len)
{
    packet[0] = 'S';
    packet[1] = 'D';
    packet[2] = type;
    packet[3] = flags;
    packet[4] = seq & 0xFF;
    packet[5] = seq >> 8;
    packet[6] = len & 0xFF;
    packet[7] = len >> 8;
    seq++;
}

static void copy_from_ring(uint8_t* dst, uint64_t from, uint32_t len)
{
    uint32_t off = (uint32_t)(from % RING_SIZE);
    uint32_t first = RING_SIZE - off;

    if(first > len)
        first = len;

    memcpy(dst, ring + off, first);

    if(len > first)
        memcpy(dst + first, ring, len - first);
}

//Pushes a whole buffer into the CDC FIFO, servicing USB meanwhile. Returns false if the host went away.
static bool usb_write_all(const uint8_t* data, uint32_t len)
{
    uint64_t lastProgress = time_us_64();

    while(len)
    {
        uint32_t avail = tud_cdc_write_available();

        if(avail)
        {
            if(avail > len)
                avail = len;

            uint32_t n = tud_cdc_write(data, avail);
            data += n;
            len -= n;
            lastProgress = time_us_64();
        }

        tud_cdc_write_flush();
        tud_task();

        if(!tud_cdc_connected())
            return false;

        if(time_us_64() - lastProgress > 2000000) //Host is not reading anymore
            return false;
    }

    return true;
}

static void discard_input()
{
    uint8_t junk[64];

    while(tud_cdc_available())
        tud_cdc_read(junk, sizeof(junk));
}

void StreamRun(void (*idleHook)(void))
{
    //The stdio USB background task (a user IRQ on this core) calls tud_task() too, mask it while we own USB
    uint32_t userIrqMask = 0;

    for(uint irq = FIRST_USER_IRQ; irq < FIRST_USER_IRQ + NUM_USER_IRQS; irq++)
    {
        if(irq_is_enabled(irq))
        {
            userIrqMask |= 1u << (irq - FIRST_USER_IRQ);
            irq_set_enabled(irq, false);
        }
    }

    uint64_t sent = 0;
    uint64_t lastSend = time_us_64();
    uint64_t lastIdle = lastSend;
    uint8_t reason = END_HOST_STOP;
    bool overflow = false;
    bool hostGone = false;
    bool stopping = false;
    uint32_t pioStallMask = 1u << (PIO_FDEBUG_RXSTALL_LSB + smStream);

    STREAM_PIO->fdebug = pioStallMask;
    pio_sm_set_enabled(STREAM_PIO, smStream, true);

    for(;;)
    {
        tud_task();

        if(!stopping)
        {
            if(tud_cdc_available())
            {
                discard_input();
                stopping = true;
            }
            else if(!tud_cdc_connected())
            {
                hostGone = true;
                stopping = true;
            }

            uint64_t p = produced_bytes(false);

            if(p - sent > RING_SIZE - OVERFLOW_GUARD || (STREAM_PIO->fdebug & pioStallMask))
            {
                overflow = true;
                reason = END_OVERFLOW;
                stopping = true;
            }

            if(stopping)
            {
                //Freeze the producer and let the DMA empty the FIFO, everything in the ring is then final
                pio_sm_set_enabled(STREAM_PIO, smStream, false);
                uint64_t t0 = time_us_64();
                while(!pio_sm_is_rx_fifo_empty(STREAM_PIO, smStream) && time_us_64() - t0 < 1000);
                busy_wait_us(20);

                if(!pio_sm_is_rx_fifo_empty(STREAM_PIO, smStream))
                    reason = END_INTERNAL;
            }
        }

        if(hostGone)
            break;

        //Any further bytes (rest of the stop frame) are swallowed here, never parsed as a command
        if(stopping)
            discard_input();

        uint64_t p = produced_bytes(stopping);

        if(p - sent > RING_SIZE)
        {
            //Data at the read position was overwritten, nothing else can be sent as valid
            overflow = true;
            reason = END_OVERFLOW;
            break;
        }

        uint64_t pending = p - sent;

        if(pending >= MAX_PAYLOAD || (pending >= 4 && (stopping || time_us_64() - lastSend > FLUSH_INTERVAL_US)))
        {
            uint32_t len = pending > MAX_PAYLOAD ? MAX_PAYLOAD : (uint32_t)(pending & ~3ull);

            if(stopping || tud_cdc_write_available() >= HEADER_SIZE + len)
            {
                copy_from_ring(packet + HEADER_SIZE, sent, len);

                //Make sure the producer did not lap the region while we copied it
                if(!stopping && produced_bytes(true) - sent > RING_SIZE - 64)
                {
                    overflow = true;
                    reason = END_OVERFLOW;
                    pio_sm_set_enabled(STREAM_PIO, smStream, false);
                    break;
                }

                put_header(PKT_DATA, 0, len);

                if(!usb_write_all(packet, HEADER_SIZE + len))
                {
                    hostGone = true;
                    break;
                }

                sent += len;
                lastSend = time_us_64();
            }
        }
        else if(stopping)
            break; //Everything drained

        if(time_us_64() - lastIdle > 50000)
        {
            lastIdle = time_us_64();

            if(idleHook)
                idleHook();
        }
    }

    uint64_t totalSamples = sent * 8 / streamPinCount;

    release_resources();

    if(!hostGone)
    {
        //Give the remainder of a split stop frame a moment to arrive and drop it before END: the host sends
        //its next command as soon as END arrives, that one must reach the command parser intact
        if(stopping && reason == END_HOST_STOP)
        {
            uint64_t t0 = time_us_64();

            while(time_us_64() - t0 < 3000)
            {
                tud_task();
                discard_input();
            }
        }

        put_header(PKT_END, overflow ? 1 : 0, 12);
        memcpy(packet + HEADER_SIZE, &totalSamples, 8);
        packet[HEADER_SIZE + 8] = reason;
        packet[HEADER_SIZE + 9] = 0;
        packet[HEADER_SIZE + 10] = 0;
        packet[HEADER_SIZE + 11] = 0;

        if(usb_write_all(packet, HEADER_SIZE + 12))
        {
            //Wait until the FIFO is out
            uint64_t t0 = time_us_64();

            while(tud_cdc_write_available() < CFG_TUD_CDC_TX_BUFSIZE && time_us_64() - t0 < 100000)
            {
                tud_task();
                tud_cdc_write_flush();
            }
        }
    }
    else
    {
        tud_cdc_write_clear();
        discard_input();
    }

    for(uint irq = FIRST_USER_IRQ; irq < FIRST_USER_IRQ + NUM_USER_IRQS; irq++)
        if(userIrqMask & (1u << (irq - FIRST_USER_IRQ)))
            irq_set_enabled(irq, true);
}
