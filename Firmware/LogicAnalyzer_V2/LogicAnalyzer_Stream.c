//Continuous USB streaming for the LogicAnalyzer (protocol in docs/STREAMING_PROTOCOL.md)
//
//Data path: a PIO state machine samples N consecutive pins (or an internal counter) and autopushes 32-bit words.
//Two chained DMA channels move those words into the capture buffer, used as a ring split in two halves; each
//channel fills one half and triggers the other one, and a DMA IRQ rewinds the finished channel's write address.
//Core0 only copies finished ring data into framed packets and pushes them to the TinyUSB CDC FIFO.
//
//RLE mode (mode 1): the PIO program itself only pushes a word when the input changes (or a run saturates), see
//build_rle_program(). Every program path takes exactly T cycles, so the sample spacing is exact.
//
//Test sources 2/3: a second state machine of the same PIO drives COMPLEX_TRIGGER_OUT_PIN (an output on the board)
//with an exactly timed pattern; the sampler reads that pin. Both are started with synchronized clock dividers.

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
#define PKT_RLE 3
#define PKT_RATE 4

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
static uint8_t streamMode;
static uint32_t streamCycles;  //PIO clock divider * cycles per sample
static uint32_t rleTopPc;      //Absolute address of the RLE loop top

static uint16_t programInstr[32];
static struct pio_program streamProgram = { .instructions = programInstr, .length = 1, .origin = -1 };
static pio_sm_config smConfig;

//Test pattern generator (sources 2/3)
static int smGen = -1;
static int offGen = -1;
static int dmaGenA = -1;
static int dmaGenB = -1;
static uint16_t genInstr[8];
static struct pio_program genProgram = { .instructions = genInstr, .length = 1, .origin = -1 };
//Sparse pattern: run k lasts (k mod 64) + 1 samples, the generator gets (length - 1) per run
static uint32_t genTable[64] __attribute__((aligned(256)));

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

static void release_generator()
{
    if(smGen >= 0)
        pio_sm_set_enabled(STREAM_PIO, smGen, false);

    if(dmaGenA >= 0 && dmaGenB >= 0)
    {
        hw_clear_bits(&dma_hw->ch[dmaGenA].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);
        hw_clear_bits(&dma_hw->ch[dmaGenB].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);
        dma_channel_abort(dmaGenA);
        dma_channel_abort(dmaGenB);
    }

    if(dmaGenA >= 0)
        dma_channel_unclaim(dmaGenA);
    if(dmaGenB >= 0)
        dma_channel_unclaim(dmaGenB);

    dmaGenA = dmaGenB = -1;

    if(smGen >= 0)
    {
        pio_sm_clear_fifos(STREAM_PIO, smGen);
        pio_sm_unclaim(STREAM_PIO, smGen);
        gpio_deinit(streamFirstPin);
    }

    if(offGen >= 0)
        pio_remove_program(STREAM_PIO, &genProgram, offGen);

    smGen = -1;
    offGen = -1;
}

static void release_resources()
{
    if(smStream >= 0)
    {
        pio_sm_set_enabled(STREAM_PIO, smStream, false);
    }

    release_generator();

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

uint32_t StreamRleMaxFreq(void)
{
    return clock_get_hz(clk_sys) / STREAM_RLE_MIN_T;
}

//Spreads 'total' delay cycles over the given instructions (5-bit delay field, no side-set)
static bool pad_delay(uint16_t* prog, const uint8_t* idx, int count, uint32_t total)
{
    for(int i = 0; i < count && total; i++)
    {
        uint32_t d = total > 31 ? 31 : total;
        prog[idx[i]] |= pio_encode_delay(d);
        total -= d;
    }

    return total == 0;
}

//RLE sampler, cycle exact. Config: in_shift LEFT, no autopush; out_shift LEFT, no autopull; RX FIFO joined.
//X = previous value, OSR = run counter, Y = scratch. ISR is empty at "top" on every path.
//OSR counts up from P = ~0 << (32-N) (field = low 32-N bits = samples in the run - 1); the field is all ones exactly
//when OSR == ~0, which the "~osr, jmp y--" increment detects for free (saturation: max run 2^(32-N)).
//Record = (field << N) | value, built with two left-shifting INs (32 bits in total, so ISR's old content is shifted out).
//
//  RP2040 (prefix "in pins / mov y, isr" because MOV from PINS is not masked to N bits on PIO v0):
//   0 change: in osr, 32-N       ; record: run length - 1 ...
//   1         in x, N            ; ... and the previous value
//   2         push block
//   3         mov x, y           ; X = new value
//   4         mov osr, ~null     ; counter = P
//   5         out null, 32-N     ; falls into top
//   6 top:    in pins, N         ; SAMPLE (ISR empty -> ISR = cur)              <- wrap target
//   7         mov y, isr
//   8         jmp x!=y, change
//   9         mov y, ~osr        ; same value: Y = ~counter
//  10         jmp y--, cont      ; Y == 0 -> counter saturated, fall into sat
//  11 sat:    in osr, 32-N       ; field = all ones = 2^(32-N) samples
//  12         in x, N
//  13         push block
//  14         out null, 32-N     ; OSR was ~0 -> P                               <- wrap
//  15 cont:   mov osr, ~y        ; counter + 1
//  16         mov isr, null      ; ISR still holds cur, empty it
//  17         jmp top
//  Paths (instructions, top to top): same 8, change 9, sat 9 -> T >= 9. Delays pad each path to exactly T.
//
//  RP2350 (MOV from PINS honours IN_COUNT): "top: mov y, pins" replaces in/mov, ISR is never dirtied:
//   0..5 as above, 6 top: mov y, pins, 7 jmp x!=y change, 8 mov y, ~osr, 9 jmp y-- cont,
//   10..13 sat (as 11..14), 14 cont: mov osr, ~y, 15 jmp top.  Paths: same 6, change 8, sat 8 -> T >= 8.
static bool build_rle_program(uint32_t t, uint32_t n)
{
    uint16_t* p = programInstr;
    uint32_t f = 32 - n;
    uint32_t top = 6;

    p[0] = pio_encode_in(pio_osr, f);
    p[1] = pio_encode_in(pio_x, n);
    p[2] = pio_encode_push(false, true);
    p[3] = pio_encode_mov(pio_x, pio_y);
    p[4] = pio_encode_mov_not(pio_osr, pio_null);
    p[5] = pio_encode_out(pio_null, f);

#if PICO_RP2350
    //UNTESTED on hardware
    p[6] = pio_encode_mov(pio_y, pio_pins);
    p[7] = pio_encode_jmp_x_ne_y(0);
    p[8] = pio_encode_mov_not(pio_y, pio_osr);
    p[9] = pio_encode_jmp_y_dec(14);
    p[10] = pio_encode_in(pio_osr, f);
    p[11] = pio_encode_in(pio_x, n);
    p[12] = pio_encode_push(false, true);
    p[13] = pio_encode_out(pio_null, f);
    p[14] = pio_encode_mov_not(pio_osr, pio_y);
    p[15] = pio_encode_jmp(top);
    streamProgram.length = 16;

    static const uint8_t chg[] = { 0, 1, 2, 3, 4, 5 };
    static const uint8_t sat[] = { 10, 11, 12, 13 };
    static const uint8_t cont[] = { 14, 15 };
    uint32_t lenChange = 8, lenSat = 8, lenSame = 6;
#else
    p[6] = pio_encode_in(pio_pins, n);
    p[7] = pio_encode_mov(pio_y, pio_isr);
    p[8] = pio_encode_jmp_x_ne_y(0);
    p[9] = pio_encode_mov_not(pio_y, pio_osr);
    p[10] = pio_encode_jmp_y_dec(15);
    p[11] = pio_encode_in(pio_osr, f);
    p[12] = pio_encode_in(pio_x, n);
    p[13] = pio_encode_push(false, true);
    p[14] = pio_encode_out(pio_null, f);
    p[15] = pio_encode_mov_not(pio_osr, pio_y);
    p[16] = pio_encode_mov(pio_isr, pio_null);
    p[17] = pio_encode_jmp(top);
    streamProgram.length = 18;

    static const uint8_t chg[] = { 0, 1, 2, 3, 4, 5 };
    static const uint8_t sat[] = { 11, 12, 13, 14 };
    static const uint8_t cont[] = { 15, 16, 17 };
    uint32_t lenChange = 9, lenSat = 9, lenSame = 8;
#endif

    if(t < lenChange || t < lenSat || t < lenSame)
        return false;

    return pad_delay(p, chg, sizeof(chg), t - lenChange) &&
           pad_delay(p, sat, sizeof(sat), t - lenSat) &&
           pad_delay(p, cont, sizeof(cont), t - lenSame);
}

//Pattern generator programs, T cycles per sample. The output changes 2 (sparse) / 1 (dense) cycles after a sample
//period boundary; with T >= 8 the sampler (which sees the pin through the 2-flop synchronizer) has >= 3 cycles of
//margin on both sides of every edge.
static void build_generator_program(uint32_t t, uint8_t source)
{
    if(source == 2)
    {
        //  0 wait: jmp y--, wait [T-1]   ; remaining (len - 1) sample periods
        //  1 top:  out y, 32             ; Y = len - 1 (autopull from the DMA-fed table)     <- wrap target
        //  2       mov x, ~x             ; toggle level
        //  3       mov pins, x  [T-4]    ; EDGE
        //  4       jmp y--, wait         ; first period = T cycles; len 1 falls through   <- wrap
        genInstr[0] = pio_encode_jmp_y_dec(0) | pio_encode_delay(t - 1);
        genInstr[1] = pio_encode_out(pio_y, 32);
        genInstr[2] = pio_encode_mov_not(pio_x, pio_x);
        genInstr[3] = pio_encode_mov(pio_pins, pio_x) | pio_encode_delay(t - 4);
        genInstr[4] = pio_encode_jmp_y_dec(0);
        genProgram.length = 5;
    }
    else
    {
        //  0 mov x, ~x ; 1 mov pins, x [T-2]   (wraps): toggles every sample period
        genInstr[0] = pio_encode_mov_not(pio_x, pio_x);
        genInstr[1] = pio_encode_mov(pio_pins, pio_x) | pio_encode_delay(t - 2);
        genProgram.length = 2;
    }
}

STREAM_RESULT StreamPrepare(const STREAM_REQUEST* request)
{
    uint8_t first = request->firstChannel;
    uint8_t count = request->channelCount;
    uint32_t freq = request->frequency;
    uint8_t source = request->source;
    uint8_t mode = request->mode;

    if(mode > 1 || source > 3)
        return STREAM_ERR_PARAMS;

    if(count != 1 && count != 2 && count != 4 && count != 8 && count != 16)
        return STREAM_ERR_PARAMS;

    if(source >= 2)
    {
#ifdef SUPPORTS_COMPLEX_TRIGGER
        if(count != 1)
            return STREAM_ERR_PARAMS;
#else
        return STREAM_ERR_PARAMS;
#endif
    }
    else
    {
        if(first + count > MAX_CHANNELS)
            return STREAM_ERR_PARAMS;

        //PIO "in pins" reads consecutive GPIOs, the channel block must map to consecutive pins
        if(pinMap[first + count - 1] - pinMap[first] != count - 1)
            return STREAM_ERR_PARAMS;
    }

    if(mode == 1 && source == 1)
        return STREAM_ERR_MODE;

    uint32_t sys = clock_get_hz(clk_sys);
    uint32_t tMin = mode == 1 ? STREAM_RLE_MIN_T : (source >= 2 ? 8 : 3);
    uint32_t tMax = 32;
    uint32_t maxFreq = mode == 1 ? sys / tMin : STREAM_HARD_MAX_FREQ;

    if(freq < STREAM_MIN_FREQ || freq > maxFreq || freq > sys / tMin)
        return STREAM_ERR_FREQ;

    //Integer divider only (no fractional jitter): pick div and T with sys / (div * T) closest to the request,
    //an exact combination wins when one exists
    uint32_t bestT = 0, bestDiv = 0;
    double bestErr = 1e30;

    for(uint32_t t = tMin; t <= tMax; t++)
    {
        uint64_t den = (uint64_t)freq * t;
        uint64_t d0 = sys / den;

        for(uint64_t div = d0; div <= d0 + 1; div++)
        {
            if(div < 1 || div > 65535)
                continue;

            uint64_t c = div * t;
            double err = (double)sys / (double)c - (double)freq;

            if(err < 0)
                err = -err;

            if(err < bestErr)
            {
                bestErr = err;
                bestT = t;
                bestDiv = (uint32_t)div;
            }
        }

        if(bestErr == 0)
            break;
    }

    if(!bestT)
        return STREAM_ERR_FREQ;

    streamFirstPin = source >= 2 ? COMPLEX_TRIGGER_OUT_PIN : pinMap[first];
    streamPinCount = count;
    streamSource = source;
    streamMode = mode;
    streamCycles = bestDiv * bestT;

    //Build the sampler program. Every variant takes exactly bestT PIO cycles per sample.
    if(mode == 1)
    {
        if(!build_rle_program(bestT, count))
            return STREAM_ERR_FREQ;
    }
    else if(source != 1)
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

    if(source >= 2)
        build_generator_program(bestT, source);

    if(!pio_can_add_program(STREAM_PIO, &streamProgram))
        return STREAM_ERR_BUSY;

    smStream = pio_claim_unused_sm(STREAM_PIO, false);

    if(smStream < 0)
        return STREAM_ERR_BUSY;

    //Relocation patches jmp targets, the program is relocatable
    offStream = pio_add_program(STREAM_PIO, &streamProgram);

    if(source >= 2)
    {
        if(!pio_can_add_program(STREAM_PIO, &genProgram))
        {
            release_resources();
            return STREAM_ERR_BUSY;
        }

        smGen = pio_claim_unused_sm(STREAM_PIO, false);

        if(smGen < 0)
        {
            release_resources();
            return STREAM_ERR_BUSY;
        }

        offGen = pio_add_program(STREAM_PIO, &genProgram);

        if(source == 2)
        {
            dmaGenA = dma_claim_unused_channel(false);
            dmaGenB = dma_claim_unused_channel(false);

            if(dmaGenA < 0 || dmaGenB < 0)
            {
                release_resources();
                return STREAM_ERR_BUSY;
            }
        }
    }

    dmaA = dma_claim_unused_channel(false);
    dmaB = dma_claim_unused_channel(false);

    if(dmaA < 0 || dmaB < 0)
    {
        release_resources();
        return STREAM_ERR_BUSY;
    }

    if(source == 0)
    {
        for(int i = 0; i < count; i++)
            pio_gpio_init(STREAM_PIO, streamFirstPin + i);

        pio_sm_set_consecutive_pindirs(STREAM_PIO, smStream, streamFirstPin, count, false);
    }

    smConfig = pio_get_default_sm_config();
    sm_config_set_in_pins(&smConfig, streamFirstPin);
    sm_config_set_fifo_join(&smConfig, PIO_FIFO_JOIN_RX);
    sm_config_set_clkdiv_int_frac8(&smConfig, bestDiv, 0);

    if(mode == 1)
    {
        rleTopPc = offStream + 6;
        sm_config_set_wrap(&smConfig, rleTopPc, offStream + (streamProgram.length == 18 ? 14 : 13));
        sm_config_set_in_shift(&smConfig, false, false, 32);
        sm_config_set_out_shift(&smConfig, false, false, 32);
#if PICO_RP2350
        sm_config_set_in_pin_count(&smConfig, count);
#endif
    }
    else
    {
        sm_config_set_wrap(&smConfig, offStream, offStream + streamProgram.length - 1);
        sm_config_set_in_shift(&smConfig, true, true, 32); //Shift right: earliest sample ends in the LSBs
    }

    pio_sm_set_enabled(STREAM_PIO, smStream, false);
    pio_sm_init(STREAM_PIO, smStream, mode == 1 ? rleTopPc : offStream, &smConfig);

    if(mode == 1)
    {
        //X = 0 (value of the virtual sample before sample 0), ISR empty, counter = P (field 0)
        pio_sm_exec(STREAM_PIO, smStream, pio_encode_mov(pio_x, pio_null));
        pio_sm_exec(STREAM_PIO, smStream, pio_encode_mov(pio_isr, pio_null));
        pio_sm_exec(STREAM_PIO, smStream, pio_encode_mov_not(pio_osr, pio_null));
        pio_sm_exec(STREAM_PIO, smStream, pio_encode_out(pio_null, 32 - count));
    }
    else
    {
        //Counter starts at ~0xFFFFFFFF = 0 so the first test sample is zero
        pio_sm_exec(STREAM_PIO, smStream, pio_encode_mov_not(pio_x, pio_null));
    }

    if(source >= 2)
    {
        //Generator: drives the trigger-out pin (an output on the board), never a channel input
        pio_sm_config gc = pio_get_default_sm_config();
        sm_config_set_out_pins(&gc, streamFirstPin, 1);
        sm_config_set_clkdiv_int_frac8(&gc, bestDiv, 0);

        if(source == 2)
        {
            sm_config_set_wrap(&gc, offGen + 1, offGen + 4);
            sm_config_set_out_shift(&gc, true, true, 32);
            sm_config_set_fifo_join(&gc, PIO_FIFO_JOIN_TX);
        }
        else
            sm_config_set_wrap(&gc, offGen, offGen + 1);

        pio_sm_set_enabled(STREAM_PIO, smGen, false);
        pio_sm_init(STREAM_PIO, smGen, source == 2 ? offGen + 1 : offGen, &gc);
        pio_sm_exec(STREAM_PIO, smGen, pio_encode_mov(pio_x, pio_null));
        pio_sm_set_pins_with_mask(STREAM_PIO, smGen, 0, 1u << streamFirstPin);
        pio_sm_set_pindirs_with_mask(STREAM_PIO, smGen, 1u << streamFirstPin, 1u << streamFirstPin);
        pio_gpio_init(STREAM_PIO, streamFirstPin);

        if(source == 2)
        {
            for(int i = 0; i < 64; i++)
                genTable[i] = i;

            //Two channels chained to each other, each sends the 64-entry table once (read ring wrap), forever
            dma_channel_config ga = dma_channel_get_default_config(dmaGenA);
            channel_config_set_transfer_data_size(&ga, DMA_SIZE_32);
            channel_config_set_read_increment(&ga, true);
            channel_config_set_write_increment(&ga, false);
            channel_config_set_ring(&ga, false, 8);
            channel_config_set_dreq(&ga, pio_get_dreq(STREAM_PIO, smGen, true));
            channel_config_set_chain_to(&ga, dmaGenB);

            dma_channel_config gb = ga;
            channel_config_set_chain_to(&gb, dmaGenA);

            dma_channel_configure(dmaGenB, &gb, &STREAM_PIO->txf[smGen], genTable, 64, false);
            dma_channel_configure(dmaGenA, &ga, &STREAM_PIO->txf[smGen], genTable, 64, true);

            //Let the DMA fill the TX FIFO before the start
            uint64_t t0 = time_us_64();
            while(!pio_sm_is_tx_fifo_full(STREAM_PIO, smGen) && time_us_64() - t0 < 1000);
        }
    }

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

//Stops the sampler (and the generator). RLE: the sampler is first parked at the loop top so its state is
//consistent, then the final open run is pushed (unless flushRun is false: after an RX stall the timing is broken).
static void stop_producer(bool flushRun)
{
    if(streamMode == 1)
    {
        //Replace "top" with "jmp top": the current iteration finishes normally (every path ends at top), then
        //the SM spins there. One sample period is the longest path, wait two.
        STREAM_PIO->instr_mem[rleTopPc] = pio_encode_jmp(rleTopPc);
        uint32_t waitUs = (uint32_t)(((uint64_t)streamCycles * 2000000ull) / clock_get_hz(clk_sys)) + 2;
        busy_wait_us(waitUs);
        pio_sm_set_enabled(STREAM_PIO, smStream, false);

        if(flushRun && pio_sm_get_pc(STREAM_PIO, smStream) == rleTopPc)
        {
            //ISR is empty at top: record = (counter field << N) | X
            uint64_t t0 = time_us_64();
            while(pio_sm_is_rx_fifo_full(STREAM_PIO, smStream) && time_us_64() - t0 < 1000);
            pio_sm_exec(STREAM_PIO, smStream, pio_encode_in(pio_osr, 32 - streamPinCount));
            pio_sm_exec(STREAM_PIO, smStream, pio_encode_in(pio_x, streamPinCount));
            pio_sm_exec(STREAM_PIO, smStream, pio_encode_push(false, false));
        }
    }
    else
        pio_sm_set_enabled(STREAM_PIO, smStream, false);

    if(smGen >= 0)
        pio_sm_set_enabled(STREAM_PIO, smGen, false);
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
    uint64_t runSamples = 0; //RLE: sum of the run lengths sent
    uint8_t reason = END_HOST_STOP;
    bool overflow = false;
    bool hostGone = false;
    bool stopping = false;
    uint32_t pioStallMask = 1u << (PIO_FDEBUG_RXSTALL_LSB + smStream);
    uint32_t genStallMask = smGen >= 0 ? 1u << (PIO_FDEBUG_TXSTALL_LSB + smGen) : 0;
    uint8_t dataType = streamMode == 1 ? PKT_RLE : PKT_DATA;

    //First packet: the exact sample rate
    uint32_t sys = clock_get_hz(clk_sys);
    put_header(PKT_RATE, 0, 8);
    memcpy(packet + HEADER_SIZE, &sys, 4);
    memcpy(packet + HEADER_SIZE + 4, &streamCycles, 4);
    hostGone = !usb_write_all(packet, HEADER_SIZE + 8);

    STREAM_PIO->fdebug = pioStallMask | genStallMask;

    if(smGen >= 0)
        pio_enable_sm_mask_in_sync(STREAM_PIO, (1u << smStream) | (1u << smGen));
    else
        pio_sm_set_enabled(STREAM_PIO, smStream, true);

    uint64_t lastSend = time_us_64();
    uint64_t lastIdle = lastSend;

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
            uint32_t dbg = STREAM_PIO->fdebug;
            bool rxStall = (dbg & pioStallMask) != 0;

            if(p - sent > RING_SIZE - OVERFLOW_GUARD || rxStall)
            {
                overflow = true;
                reason = END_OVERFLOW;
                stopping = true;
            }

            if(dbg & genStallMask) //Test pattern generator starved: the pattern is not exact anymore
            {
                reason = END_INTERNAL;
                stopping = true;
            }

            if(stopping)
            {
                //Freeze the producer and let the DMA empty the FIFO, everything in the ring is then final
                stop_producer(!rxStall);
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

                if(streamMode == 1)
                {
                    const uint32_t* w = (const uint32_t*)(packet + HEADER_SIZE);

                    for(uint32_t i = 0; i < len / 4; i++)
                        runSamples += (w[i] >> streamPinCount) + 1;
                }

                put_header(dataType, 0, len);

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

    uint64_t totalSamples = streamMode == 1 ? (runSamples ? runSamples - 1 : 0) : sent * 8 / streamPinCount;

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
