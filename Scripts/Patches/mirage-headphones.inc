/* SPDX-License-Identifier: GPL-2.0-or-later
 * Windows 虚拟 A2DP 接收端。独立的 ACL 句柄，外部 H4 桥仍由手机端使用。
 */
#include "qemu/error-report.h"
#include <mmsystem.h>
#include <sbc/sbc.h>

#define HP_HANDLE 3
#define HP_NAME "Mirage Headphones"
#define HP_SDP 0x40
#define HP_CONTROL 0x41
#define HP_MEDIA 0x42

static const uint8_t hp_addr[6] = { 0x03, 0x48, 0x50, 0xee, 0xff, 0xc2 };

typedef struct MirageHeadphones {
    bool authenticated, encrypt_pending, auth_pending;
    bool configured, opened, streaming;
    uint8_t security, ident, config[4];
    uint16_t remote[3];
    uint8_t rx[4096];
    unsigned used;
    HMODULE library;
    __typeof__(sbc_init) *init;
    __typeof__(sbc_decode) *decode;
    __typeof__(sbc_finish) *finish;
    sbc_t decoder;
    bool decoding, reported;
    HWAVEOUT speaker;
    WAVEHDR headers[16];
    uint8_t pcm[16][8192];
    unsigned slot, rate, channels;
} MirageHeadphones;

static void hp_audio_close(MirageHeadphones *h)
{
    h->reported = false;
    if (h->speaker) {
        waveOutReset(h->speaker);
        for (int i = 0; i < ARRAY_SIZE(h->headers); i++) {
            WAVEHDR *w = &h->headers[i];
            if (w->dwFlags & WHDR_PREPARED) {
                waveOutUnprepareHeader(h->speaker, w, sizeof(*w));
            }
        }
        waveOutClose(h->speaker);
        h->speaker = NULL;
    }
    if (h->decoding) {
        h->finish(&h->decoder);
        h->decoding = false;
    }
}

static void hp_reset(BesBtssState *s)
{
    MirageHeadphones *h = s->headphones;
    if (h) {
        hp_audio_close(h);
        if (h->library) {
            FreeLibrary(h->library);
        }
        g_free(h);
        s->headphones = NULL;
    }
}

static bool hp_decoder(MirageHeadphones *h)
{
    if (!h->library) {
        h->library = LoadLibraryExW(L"libsbc-1.dll", NULL,
                                    LOAD_LIBRARY_SEARCH_APPLICATION_DIR);
        if (!h->library) {
            return false;
        }
        h->init = (void *)GetProcAddress(h->library, "sbc_init");
        h->decode = (void *)GetProcAddress(h->library, "sbc_decode");
        h->finish = (void *)GetProcAddress(h->library, "sbc_finish");
    }
    if (!h->decoding && h->init && h->decode && h->finish) {
        h->decoding = h->init(&h->decoder, 0) == 0;
    }
    return h->decoding;
}

static bool hp_speaker(MirageHeadphones *h)
{
    static const unsigned rates[] = {16000, 32000, 44100, 48000};
    unsigned rate = rates[h->decoder.frequency & 3];
    unsigned channels = h->decoder.mode == SBC_MODE_MONO ? 1 : 2;
    WAVEFORMATEX fmt = { WAVE_FORMAT_PCM, channels, rate,
                         rate * channels * 2, channels * 2, 16, 0 };
    if (h->speaker) {
        return h->rate == rate && h->channels == channels;
    }
    h->rate = rate;
    h->channels = channels;
    if (waveOutOpen(&h->speaker, WAVE_MAPPER, &fmt, 0, 0,
                    CALLBACK_NULL) != MMSYSERR_NOERROR) {
        h->speaker = NULL;
        warn_report_once("Mirage Headphones: cannot open Windows audio output");
        return false;
    }
    return true;
}

static void hp_media(MirageHeadphones *h, const uint8_t *p, unsigned len)
{
    /* RTP 固定头、CSRC 列表、扩展头和尾部填充。 */
    if (!h->streaming || len < 13 || (p[0] >> 6) != 2) {
        return;
    }
    unsigned off = 12 + 4 * (p[0] & 15);
    if (p[0] & 0x20) {
        if (!p[len - 1] || p[len - 1] > len) {
            return;
        }
        len -= p[len - 1];
    }
    if (p[0] & 0x10) {
        if (off + 4 > len) {
            return;
        }
        off += 4 + 4 * lduw_be_p(p + off + 2);
    }
    if (off >= len || (p[off] & 0x80) || !hp_decoder(h)) {
        return;
    }
    /* 每个 RTP 包使用一个独立的 PCM 缓冲，异步交给 Windows 播放。 */
    unsigned count = p[off++] & 15, total = 0;
    unsigned i = h->slot;
    WAVEHDR *w = &h->headers[i];
    if (w->dwFlags & WHDR_INQUEUE) {
        return;
    }
    if ((w->dwFlags & WHDR_PREPARED) &&
        waveOutUnprepareHeader(h->speaker, w, sizeof(*w))) {
        return;
    }
    for (unsigned j = 0; j < count; j++) {
        size_t written = 0;
        if (off >= len || p[off] != 0x9c) {
            return;
        }
        ssize_t used = h->decode(&h->decoder, p + off, len - off,
                                 h->pcm[i] + total, sizeof(h->pcm[i]) - total,
                                 &written);
        if (used <= 0 || used > len - off || !written) {
            return;
        }
        off += used;
        total += written;
    }
    if (!total || !hp_speaker(h)) {
        return;
    }
    *w = (WAVEHDR){ .lpData = (LPSTR)h->pcm[i], .dwBufferLength = total };
    if (!waveOutPrepareHeader(h->speaker, w, sizeof(*w)) &&
        !waveOutWrite(h->speaker, w, sizeof(*w))) {
        if (!h->reported) {
            info_report("Mirage Headphones: Windows accepted SBC audio (%u Hz, %u channels)",
                        h->rate, h->channels);
            h->reported = true;
        }
        h->slot = (i + 1) % ARRAY_SIZE(h->headers);
    }
}

/* 独立设备地址与耳机类别，扩展查询一并返回完整名称和 Audio Sink 服务。 */
static void hp_inquiry(BesBtssState *s)
{
    uint8_t p[255] = {1};
    unsigned mode = s->host[BTSS_BAND].inquiry_mode;
    memcpy(p + 1, hp_addr, 6);
    p[7] = 1;
    memcpy(p + (mode ? 9 : 10), (uint8_t[]){0x18, 0x04, 0x24}, 3);
    if (mode) {
        p[14] = (uint8_t)-28;
    }
    if (mode >= 2) {
        p[15] = sizeof(HP_NAME);
        p[16] = 9;
        memcpy(p + 17, HP_NAME, sizeof(HP_NAME) - 1);
        memcpy(p + 16 + sizeof(HP_NAME), (uint8_t[]){3, 3, 0x0b, 0x11}, 4);
    }
    btss_event(s, BTSS_BAND, mode >= 2 ? EVT_EXT_INQUIRY_RESULT :
               mode ? EVT_INQUIRY_RESULT_RSSI : EVT_INQUIRY_RESULT,
               p, mode >= 2 ? 255 : 15);
}

static void hp_auth_done(BesBtssState *s, uint8_t status)
{
    MirageHeadphones *h = s->headphones;
    uint8_t ev[] = {status, HP_HANDLE, 0, status ? 0 : 1};
    h->security = 0;
    h->authenticated = !status;
    if (h->auth_pending) {
        btss_event(s, BTSS_BAND, EVT_AUTH_COMPLETE, ev, 3);
        h->auth_pending = false;
    }
    if (h->encrypt_pending) {
        btss_event(s, BTSS_BAND, EVT_ENCRYPT_CHANGE, ev, 4);
        h->encrypt_pending = false;
    }
}

static void hp_pair(BesBtssState *s, uint16_t op, const uint8_t *p, unsigned n)
{
    MirageHeadphones *h = s->headphones;
    uint8_t ev[23] = {0};
    bool ok = h && ((h->security == 1 && (op == 0x040c || (op == 0x040b && n >= 22))) ||
                    (h->security == 2 && (op == 0x0434 || (op == 0x042b && n >= 9))) ||
                    (h->security == 3 && (op == 0x042c || op == 0x042d)));
    cmd_complete_addr(s, BTSS_BAND, op, ok ? 0 : ERR_CMD_DISALLOWED, hp_addr);
    if (!ok) {
        return;
    }
    switch (op) {
    case 0x040b:
        hp_auth_done(s, 0);
        break;
    case 0x040c:
        h->security = 2;
        btss_event(s, BTSS_BAND, EVT_IO_CAP_REQUEST, hp_addr, 6);
        break;
    case 0x042b:
        /* 无显示、无键盘的接收端，确认交给手环。 */
        h->security = 3;
        memcpy(ev, hp_addr, 6);
        ev[6] = IO_NO_IO;
        ev[8] = 4;
        btss_event(s, BTSS_BAND, EVT_IO_CAP_RESPONSE, ev, 9);
        ev[6] = ev[8] = 0;
        btss_event(s, BTSS_BAND, EVT_USER_CONFIRM, ev, 10);
        break;
    default:
        ev[0] = op == 0x042c ? 0 : ERR_AUTH_FAILURE;
        memcpy(ev + 1, hp_addr, 6);
        btss_event(s, BTSS_BAND, EVT_SSP_COMPLETE, ev, 7);
        if (op == 0x042c) {
            memcpy(ev, hp_addr, 6);
            qemu_guest_getrandom_nofail(ev + 6, 16);
            ev[22] = 4;
            btss_event(s, BTSS_BAND, EVT_LINK_KEY_NOTIFY, ev, 23);
        }
        hp_auth_done(s, op == 0x042c ? 0 : ERR_AUTH_FAILURE);
    }
}

static bool hp_command(BesBtssState *s, uint16_t op, const uint8_t *p, unsigned n)
{
    MirageHeadphones *h = s->headphones;
    uint8_t ev[255] = {0, HP_HANDLE, 0};
    bool addressed = n >= 6 && !memcmp(p, hp_addr, 6);
    if (addressed) {
        switch (op) {
        case 0x0419:
            btss_cmd_status(s, BTSS_BAND, op, 0);
            memcpy(ev + 1, hp_addr, 6);
            memcpy(ev + 7, HP_NAME, sizeof(HP_NAME));
            btss_event(s, BTSS_BAND, EVT_REMOTE_NAME, ev, sizeof(ev));
            return true;
        case 0x0405:
            btss_cmd_status(s, BTSS_BAND, op, h ? ERR_CONN_EXISTS : 0);
            if (!h) {
                s->headphones = h = g_new0(MirageHeadphones, 1);
                memcpy(ev + 3, hp_addr, 6);
                ev[9] = 1;
                btss_event(s, BTSS_BAND, EVT_CONN_COMPLETE, ev, 11);
            }
            return true;
        case 0x040b: case 0x040c: case 0x042b: case 0x042c:
        case 0x042d: case 0x0434:
            hp_pair(s, op, p, n);
            return true;
        case 0x080b:
            btss_cmd_status(s, BTSS_BAND, op, 0);
            memcpy(ev + 1, hp_addr, 6);
            ev[7] = n > 6 ? p[6] : 0;
            btss_event(s, BTSS_BAND, EVT_ROLE_CHANGE, ev, 8);
            return true;
        }
    }
    /* 只截获耳机句柄。手机和 LE 控制器继续使用原来的命令分派。 */
    if (!h || n < 2 || lduw_le_p(p) != HP_HANDLE) {
        return false;
    }
    switch (op) {
    case 0x0406:
        btss_cmd_status(s, BTSS_BAND, op, 0);
        ev[3] = ERR_LOCAL_HOST_TERM;
        btss_event(s, BTSS_BAND, EVT_DISCONN_COMPLETE, ev, 4);
        hp_reset(s);
        return true;
    case 0x0411: case 0x0413:
        btss_cmd_status(s, BTSS_BAND, op, 0);
        if (op == 0x0413 && n >= 3 && !p[2]) {
            btss_event(s, BTSS_BAND, EVT_ENCRYPT_CHANGE, ev, 4);
            return true;
        }
        h->encrypt_pending |= op == 0x0413;
        h->auth_pending |= op == 0x0411;
        if (h->authenticated) {
            hp_auth_done(s, 0);
        } else if (!h->security) {
            h->security = 1;
            btss_event(s, BTSS_BAND, EVT_LINK_KEY_REQUEST, hp_addr, 6);
        }
        return true;
    case 0x041b: case 0x041c: case 0x041d: case 0x041f:
        btss_cmd_status(s, BTSS_BAND, op, 0);
        if (op == 0x041b) {
            btss_lmp_features(s, BTSS_BAND, 0, ev + 3);
            btss_event(s, BTSS_BAND, EVT_REMOTE_FEATURES, ev, 11);
        } else if (op == 0x041c) {
            ev[3] = n > 2 ? p[2] : 0;
            ev[4] = 1;
            if (!ev[3]) {
                btss_lmp_features(s, BTSS_BAND, 0, ev + 5);
            } else if (ev[3] == 1) {
                ev[5] = 1;
            }
            btss_event(s, BTSS_BAND, EVT_REMOTE_EXT_FEATURES, ev, 13);
        } else if (op == 0x041d) {
            ev[3] = 9;
            stw_le_p(ev + 4, BTSS_MANUFACTURER);
            btss_event(s, BTSS_BAND, EVT_REMOTE_VERSION, ev, 8);
        } else {
            btss_event(s, BTSS_BAND, EVT_CLOCK_OFFSET, ev, 5);
        }
        return true;
    case 0x0803: case 0x0804:
        btss_cmd_status(s, BTSS_BAND, op, 0);
        ev[3] = op == 0x0803 ? 2 : 0;
        if (ev[3] && n >= 4) {
            memcpy(ev + 4, p + 2, 2);
        }
        btss_event(s, BTSS_BAND, EVT_MODE_CHANGE, ev, 6);
        return true;
    }
    return false;
}

/* L2CAP 应答按固件上报的 HCI 接收长度拆包。 */
static void hp_send(BesBtssState *s, uint16_t cid, const uint8_t *p, unsigned n)
{
    uint8_t frame[512], pkt[BES_BTSS_MSG_MAX];
    unsigned mtu = s->host[BTSS_BAND].acl_len;
    mtu = MIN(mtu ? mtu : sizeof(frame), sizeof(pkt) - 5);
    if (n > sizeof(frame) - 4 || DIV_ROUND_UP(n + 4, mtu) > btss_band_queue_free(s)) {
        return;
    }
    stw_le_p(frame, n);
    stw_le_p(frame + 2, cid);
    memcpy(frame + 4, p, n);
    for (unsigned off = 0; off < n + 4; off += mtu) {
        unsigned len = MIN(mtu, n + 4 - off);
        pkt[0] = H4_ACL;
        stw_le_p(pkt + 1, HP_HANDLE | (off ? 0x1000 : 0x2000));
        stw_le_p(pkt + 3, len);
        memcpy(pkt + 5, frame + off, len);
        btss_band_acl(s, pkt, len + 5);
    }
}

static void hp_channel_close(MirageHeadphones *h, uint16_t cid)
{
    if (cid == HP_CONTROL || cid == HP_MEDIA) {
        hp_audio_close(h);
        h->streaming = h->opened = false;
        h->remote[2] = 0;
        if (cid == HP_CONTROL) {
            h->configured = false;
        }
    }
    if (cid >= HP_SDP && cid <= HP_MEDIA) {
        h->remote[cid - HP_SDP] = 0;
    }
}

static void hp_signal(BesBtssState *s, const uint8_t *p, unsigned len)
{
    MirageHeadphones *h = s->headphones;
    while (len >= 4) {
        uint8_t code = p[0], id = p[1], rsp[72] = {0, id};
        unsigned n = lduw_le_p(p + 2);
        if (n > len - 4) {
            return;
        }
        p += 4;
        uint16_t cid = n >= 2 ? lduw_le_p(p) : 0;
        /* SDP、AVDTP 信令和媒体各有固定的本地通道。 */
        if (code == 2 && n >= 4) {
            uint16_t src = lduw_le_p(p + 2);
            uint16_t local = cid == 1 ? HP_SDP : cid != 25 ? 0 :
                             !h->remote[1] ? HP_CONTROL : HP_MEDIA;
            uint16_t status = !local ? 2 : src < 0x40 || h->remote[local - HP_SDP] ? 4 : 0;
            rsp[0] = 3;
            rsp[2] = 8;
            stw_le_p(rsp + 4, status ? 0 : local);
            stw_le_p(rsp + 6, src);
            stw_le_p(rsp + 8, status);
            hp_send(s, 1, rsp, 12);
            if (!status) {
                h->remote[local - HP_SDP] = src;
                if (!++h->ident) {
                    h->ident++;
                }
                uint8_t cfg[12] = {4, h->ident, 8, 0, 0, 0, 0, 0, 1, 2, 0xe8, 3};
                stw_le_p(cfg + 4, src);
                hp_send(s, 1, cfg, sizeof(cfg));
            }
        } else if (code == 4 && n >= 4 && cid >= HP_SDP && cid <= HP_MEDIA) {
            rsp[0] = 5;
            rsp[2] = 6;
            stw_le_p(rsp + 4, h->remote[cid - HP_SDP]);
            hp_send(s, 1, rsp, 10);
        } else if (code == 6 && n == 4) {
            rsp[0] = 7;
            rsp[2] = 4;
            memcpy(rsp + 4, p, 4);
            hp_send(s, 1, rsp, 8);
            hp_channel_close(h, cid);
        } else if (code == 8 && n <= 64) {
            rsp[0] = 9;
            rsp[2] = n;
            memcpy(rsp + 4, p, n);
            hp_send(s, 1, rsp, n + 4);
        } else if (code == 10 && n == 2) {
            /* 基本模式，无扩展流控和固定通道。 */
            rsp[0] = 11;
            rsp[2] = cid == 2 ? 8 : cid == 3 ? 12 : 4;
            stw_le_p(rsp + 4, cid);
            rsp[6] = rsp[2] == 4;
            hp_send(s, 1, rsp, 4 + rsp[2]);
        }
        p += n;
        len -= n + 4;
    }
}

/* Audio Sink 记录，服务句柄 0x10001，AVDTP 1.3，A2DP 1.3。 */
static const uint8_t hp_record[] = {
    0x09,0,0, 0x0a,0,1,0,1,
    0x09,0,1, 0x35,3,0x19,0x11,0x0b,
    0x09,0,4, 0x35,16,0x35,6,0x19,1,0,0x09,0,0x19,
                        0x35,6,0x19,0,0x19,0x09,1,3,
    0x09,0,5, 0x35,3,0x19,0x10,2,
    0x09,0,9, 0x35,8,0x35,6,0x19,0x11,0x0d,0x09,1,3,
    0x09,1,0, 0x25,10,'H','e','a','d','p','h','o','n','e','s',
    0x09,3,0x11, 0x09,0,1
};

static void hp_sdp(BesBtssState *s, uint16_t cid, const uint8_t *p, unsigned len)
{
    if (len < 8 || lduw_be_p(p + 3) != len - 5) {
        return;
    }
    uint8_t out[160] = {p[0] + 1, p[1], p[2]};
    unsigned pos = 5;
    bool match = false;
    if (p[0] == 4) {
        match = len >= 12 && ldl_be_p(p + 5) == 0x10001;
    } else {
        for (unsigned i = 5; i + 2 < len; i++) {
            if (p[i] == 0x19) {
                uint16_t id = lduw_be_p(p + i + 1);
                match |= id == 0x110b || id == 0x110d || id == 0x1002;
            } else if (p[i] == 0x1c && i + 16 < len) {
                match |= ldl_be_p(p + i + 1) == 0x110b;
            }
        }
    }
    if (p[0] == 2) {
        stw_be_p(out + pos, match);
        stw_be_p(out + pos + 2, match);
        pos += 4;
        if (match) {
            stl_be_p(out + pos, 0x10001);
            pos += 4;
        }
    } else if (p[0] == 4 || p[0] == 6) {
        pos += 2;
        if (p[0] == 6) {
            out[pos++] = 0x35;
            out[pos++] = match ? sizeof(hp_record) + 2 : 0;
        }
        if (match || p[0] == 4) {
            out[pos++] = 0x35;
            out[pos++] = match ? sizeof(hp_record) : 0;
            if (match) {
                memcpy(out + pos, hp_record, sizeof(hp_record));
                pos += sizeof(hp_record);
            }
        }
        stw_be_p(out + 5, pos - 7);
    } else {
        return;
    }
    out[pos++] = 0;
    stw_be_p(out + 3, pos - 5);
    hp_send(s, cid, out, pos);
}

static void hp_avdtp(BesBtssState *s, uint16_t cid, const uint8_t *p, unsigned n)
{
    MirageHeadphones *h = s->headphones;
    if (n < 2 || (p[0] & 15)) {
        return;
    }
    uint8_t op = p[1] & 63;
    uint8_t out[16] = {p[0] | 2, op};
    unsigned count = 2;
    /* 媒体传输和 SBC，44.1/48 kHz，单声道、双声道、立体声或联合立体声。 */
    static const uint8_t caps[] = {1,0,7,6,0,0,0x3f,0xff,2,53};
    switch (op) {
    case 1:
        out[count++] = 4 | (h->configured ? 2 : 0);
        out[count++] = 8;
        break;
    case 2: case 12: case 4:
        memcpy(out + count, caps, sizeof(caps));
        if (op == 4 && h->configured) {
            memcpy(out + count + 6, h->config, 4);
        }
        count += sizeof(caps);
        break;
    case 3: case 5: {
        bool found = false;
        for (unsigned at = op == 3 ? 4 : 3; at + 2 <= n; ) {
            unsigned size = p[at + 1];
            if (at + 2 + size > n) {
                break;
            }
            if (p[at] == 7 && size == 6 && !p[at + 2] && !p[at + 3] &&
                (p[at + 4] & 0x30)) {
                memcpy(h->config, p + at + 4, 4);
                found = true;
            }
            at += size + 2;
        }
        if (!found || !hp_decoder(h)) {
            out[0] |= 1;
            out[count++] = 7;
            out[count++] = 0x29;
        } else {
            h->configured = true;
        }
        break;
    }
    case 6:
        h->opened = h->configured;
        break;
    case 7:
        h->streaming = h->opened && h->configured;
        if (!h->streaming) {
            out[0] |= 1;
            out[count++] = 4;
            out[count++] = 0x31;
        }
        break;
    case 8: case 10:
        h->configured = h->opened = false;
        /* fall through */
    case 9:
        h->streaming = false;
        hp_audio_close(h);
        break;
    default:
        out[0] |= 1;
        out[count++] = 0x19;
    }
    hp_send(s, cid, out, count);
}

static void hp_acl(BesBtssState *s, uint16_t hf, const uint8_t *p, unsigned n)
{
    MirageHeadphones *h = s->headphones;
    /* 还原分片后的 L2CAP 帧，媒体永远不会转给外部手机桥。 */
    if ((hf & 0x3000) != 0x1000) {
        h->used = 0;
    } else if (!h->used) {
        return;
    }
    if (n > sizeof(h->rx) - h->used) {
        h->used = 0;
        return;
    }
    memcpy(h->rx + h->used, p, n);
    h->used += n;
    if (h->used < 4 || h->used < 4 + lduw_le_p(h->rx)) {
        return;
    }
    n = h->used - 4;
    h->used = 0;
    if (n != lduw_le_p(h->rx)) {
        return;
    }
    uint16_t cid = lduw_le_p(h->rx + 2);
    p = h->rx + 4;
    if (cid == 1) {
        hp_signal(s, p, n);
    } else if (cid == HP_SDP && h->remote[0]) {
        hp_sdp(s, h->remote[0], p, n);
    } else if (cid == HP_CONTROL && h->remote[1]) {
        hp_avdtp(s, h->remote[1], p, n);
    } else if (cid == HP_MEDIA && h->remote[2]) {
        hp_media(h, p, n);
    }
}
