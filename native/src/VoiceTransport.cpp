#include "VoiceTransport.h"
#include "NetTurbo.h"
#include <timeapi.h>
#include <sodium.h>
#include <algorithm>
#include <chrono>
#include <cstring>

namespace fc {

namespace {
inline void putBE16(uint8_t* p, uint16_t v) { p[0] = uint8_t(v >> 8); p[1] = uint8_t(v & 0xFF); }
inline void putBE32(uint8_t* p, uint32_t v) {
    p[0] = uint8_t(v >> 24); p[1] = uint8_t((v >> 16) & 0xFF);
    p[2] = uint8_t((v >> 8) & 0xFF); p[3] = uint8_t(v & 0xFF);
}
inline uint16_t getBE16(const uint8_t* p) { return uint16_t((uint16_t(p[0]) << 8) | p[1]); }
inline uint32_t getBE32(const uint8_t* p) {
    return (uint32_t(p[0]) << 24) | (uint32_t(p[1]) << 16) | (uint32_t(p[2]) << 8) | p[3];
}
inline bool isSilenceFrame(const uint8_t* p, int len) {
    return p && len == 3 && p[0] == 0xF8 && p[1] == 0xFF && p[2] == 0xFE;
}
inline int64_t steadyMs() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}
} // namespace

VoiceTransport::VoiceTransport() {
    WSADATA wsa{};
    wsa_ok_ = (WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    sodium_init();
}

VoiceTransport::~VoiceTransport() {
    {
        std::lock_guard lk(cb_mtx_);
        rx_cb_ = nullptr;
        pli_cb_ = nullptr;
    }
    disconnect();
    if (wsa_ok_) WSACleanup();
}

void VoiceTransport::daveDestroyLocked() {
    for (auto& [uid, dec] : user_decryptors_) {
        if (dec) daveDecryptorDestroy(dec);
    }
    user_decryptors_.clear();
    user_has_ratchet_.clear();
    ssrc_to_user_.clear();
    if (dave_enc_) { daveEncryptorDestroy(dave_enc_); dave_enc_ = nullptr; }
    if (dave_session_) { daveSessionDestroy(dave_session_); dave_session_ = nullptr; }
    dave_proto_ver_ = 0;
    video_ssrc_ = 0;
    dave_enc_active_.store(false);
}

bool VoiceTransport::daveInit(uint16_t protocol_version, uint64_t channel_id, const char* self_user_id, uint32_t self_ssrc) {
    std::lock_guard lk(dave_mtx_);
    self_user_id_ = self_user_id ? self_user_id : "";
    dave_proto_ver_ = protocol_version;
    if (!dave_session_) {
        dave_session_ = daveSessionCreate(nullptr, nullptr, nullptr, nullptr);
    }
    if (!dave_enc_) {
        dave_enc_ = daveEncryptorCreate();
    }
    if (!dave_session_ || !dave_enc_) return false;

    if (self_ssrc != 0) daveEncryptorAssignSsrcToCodec(dave_enc_, self_ssrc, DAVE_CODEC_OPUS);
    if (video_ssrc_ != 0) daveEncryptorAssignSsrcToCodec(dave_enc_, video_ssrc_, DAVE_CODEC_H264);
    if (protocol_version > 0) {
        daveSessionInit(dave_session_, protocol_version, channel_id, self_user_id_.c_str());
        // If upgrading live from protocol 0 -> 1 while media is already flowing, stay in passthrough until OP 22 transition!
        bool liveUnencryptedSession = (audio_tx_pkts_.load() > 0 || video_tx_pkts_.load() > 0) && !daveEncryptorHasKeyRatchet(dave_enc_);
        if (!liveUnencryptedSession) {
            daveEncryptorSetPassthroughMode(dave_enc_, false);
        }
    } else {
        daveSessionReset(dave_session_);
        daveEncryptorSetPassthroughMode(dave_enc_, true);
        dave_enc_active_.store(false);
    }
    return true;
}

void VoiceTransport::daveSetVideoSsrc(uint32_t video_ssrc) {
    if (video_ssrc == 0) return;
    {
        std::lock_guard lk(tx_mtx_);
        if (sock_ != INVALID_SOCKET) optimizeUdpSocket(sock_, true, &remote_, &qos_flow_id_);
    }
    std::lock_guard lk(dave_mtx_);
    video_ssrc_ = video_ssrc;
    if (!dave_enc_) {
        dave_enc_ = daveEncryptorCreate();
        if (dave_enc_ && dave_proto_ver_ == 0) daveEncryptorSetPassthroughMode(dave_enc_, true);
    }
    if (dave_enc_) daveEncryptorAssignSsrcToCodec(dave_enc_, video_ssrc, DAVE_CODEC_H264);
}

void VoiceTransport::daveAddUser(const char* user_id) {
    if (!user_id || !*user_id) return;
    std::lock_guard lk(dave_mtx_);
    if (!dave_session_) dave_session_ = daveSessionCreate(nullptr, nullptr, nullptr, nullptr);
    if (dave_session_) daveSessionAddRecognizedUser(dave_session_, user_id);
    auto& dec = user_decryptors_[user_id];
    if (!dec) {
        dec = daveDecryptorCreate();
        if (dec) {
            daveDecryptorTransitionToPassthroughMode(dec, dave_proto_ver_ == 0);
            user_has_ratchet_[user_id] = false;
        }
    }
    if (dec && dave_session_ && dave_proto_ver_ > 0 && !user_has_ratchet_[user_id]) {
        DAVEKeyRatchetHandle kr = daveSessionGetKeyRatchet(dave_session_, user_id);
        if (kr) {
            daveDecryptorTransitionToPassthroughMode(dec, false);
            daveDecryptorTransitionToKeyRatchet(dec, kr);
            daveKeyRatchetDestroy(kr);
            user_has_ratchet_[user_id] = true;
        }
    }
}

void VoiceTransport::daveRemoveUser(const char* user_id) {
    if (!user_id || !*user_id) return;
    std::lock_guard lk(dave_mtx_);
    if (dave_session_) daveSessionRemoveRecognizedUser(dave_session_, user_id);
    auto it = user_decryptors_.find(user_id);
    if (it != user_decryptors_.end()) {
        if (it->second) daveDecryptorDestroy(it->second);
        user_decryptors_.erase(it);
    }
    user_has_ratchet_.erase(user_id);
    // Purge stale SSRC mappings for removed user so reused SSRCs never map to old users!
    for (auto sit = ssrc_to_user_.begin(); sit != ssrc_to_user_.end(); ) {
        if (sit->second == user_id) sit = ssrc_to_user_.erase(sit);
        else ++sit;
    }
}

void VoiceTransport::daveMapSsrc(uint32_t ssrc, const char* user_id) {
    if (!user_id || !*user_id) return;
    std::lock_guard lk(dave_mtx_);
    ssrc_to_user_[ssrc] = user_id;
    auto& dec = user_decryptors_[user_id];
    if (!dec) dec = daveDecryptorCreate();
    if (dec) {
        if (dave_session_ && dave_proto_ver_ > 0) {
            DAVEKeyRatchetHandle kr = daveSessionGetKeyRatchet(dave_session_, user_id);
            if (kr) {
                daveDecryptorTransitionToPassthroughMode(dec, false);
                daveDecryptorTransitionToKeyRatchet(dec, kr);
                daveKeyRatchetDestroy(kr);
                user_has_ratchet_[user_id] = true;
            }
        } else {
            daveDecryptorTransitionToPassthroughMode(dec, true);
            user_has_ratchet_[user_id] = false;
        }
    }
}

int32_t VoiceTransport::daveGetKeyPackage(uint8_t* out_buf, int32_t cap) {
    std::lock_guard lk(dave_mtx_);
    if (!dave_session_ || !out_buf || cap <= 0) return 0;
    uint8_t* kp = nullptr;
    size_t len = 0;
    daveSessionGetMarshalledKeyPackage(dave_session_, &kp, &len);
    if (!kp || len == 0) return 0;
    int32_t n = 0;
    if (len <= size_t(cap)) {
        n = int32_t(len);
        std::memcpy(out_buf, kp, len);
    }
    daveFree(kp);
    return n;
}

void VoiceTransport::daveSetExternalSender(const uint8_t* data, int32_t len) {
    std::lock_guard lk(dave_mtx_);
    if (dave_session_ && data && len > 0) {
        daveSessionSetExternalSender(dave_session_, data, size_t(len));
    }
}

int32_t VoiceTransport::daveProcessProposals(const uint8_t* data, int32_t len, uint8_t* out_commit_welcome, int32_t cap) {
    std::lock_guard lk(dave_mtx_);
    if (!dave_session_ || !data || len <= 0) return 0;
    uint8_t* cw = nullptr;
    size_t cwLen = 0;
    daveSessionProcessProposals(dave_session_, data, size_t(len), &cw, &cwLen);
    if (!cw || cwLen == 0) return 0;
    int32_t n = 0;
    if (out_commit_welcome && cap > 0 && cwLen <= size_t(cap)) {
        n = int32_t(cwLen);
        std::memcpy(out_commit_welcome, cw, cwLen);
    }
    daveFree(cw);
    return n;
}

int32_t VoiceTransport::daveProcessCommit(const uint8_t* data, int32_t len) {
    std::lock_guard lk(dave_mtx_);
    if (!dave_session_ || !data || len <= 0) return 0;
    DAVECommitResultHandle res = daveSessionProcessCommit(dave_session_, data, size_t(len));
    if (!res) return 0;
    bool ignored = daveCommitResultIsIgnored(res);
    bool failed = daveCommitResultIsFailed(res);
    daveCommitResultDestroy(res);
    if (ignored) return 2;
    return failed ? 0 : 1;
}

bool VoiceTransport::daveProcessWelcome(const uint8_t* data, int32_t len) {
    std::lock_guard lk(dave_mtx_);
    if (!dave_session_ || !data || len <= 0) return false;
    DAVEWelcomeResultHandle res = daveSessionProcessWelcome(dave_session_, data, size_t(len));
    if (!res) return false;
    daveWelcomeResultDestroy(res);
    return true;
}

void VoiceTransport::daveRefreshRatchetsLocked(uint16_t protocol_version) {
    dave_proto_ver_ = protocol_version;
    if (!dave_session_) return;
    if (protocol_version == 0) {
        if (dave_enc_) daveEncryptorSetPassthroughMode(dave_enc_, true);
        dave_enc_active_.store(false);
        for (auto& [uid, dec] : user_decryptors_) {
            if (dec) daveDecryptorTransitionToPassthroughMode(dec, true);
            user_has_ratchet_[uid] = false;
        }
        return;
    }

    if (dave_enc_ && !self_user_id_.empty()) {
        DAVEKeyRatchetHandle selfKr = daveSessionGetKeyRatchet(dave_session_, self_user_id_.c_str());
        if (selfKr) {
            daveEncryptorSetPassthroughMode(dave_enc_, false);
            daveEncryptorSetKeyRatchet(dave_enc_, selfKr);
            daveKeyRatchetDestroy(selfKr);
            dave_enc_active_.store(true);
        }
    }
    for (auto& [uid, dec] : user_decryptors_) {
        if (!dec) continue;
        DAVEKeyRatchetHandle kr = daveSessionGetKeyRatchet(dave_session_, uid.c_str());
        if (kr) {
            daveDecryptorTransitionToPassthroughMode(dec, false);
            daveDecryptorTransitionToKeyRatchet(dec, kr);
            daveKeyRatchetDestroy(kr);
            user_has_ratchet_[uid] = true;
        }
    }
}

void VoiceTransport::daveExecuteTransition(uint16_t protocol_version) {
    std::lock_guard lk(dave_mtx_);
    daveRefreshRatchetsLocked(protocol_version);
}

bool VoiceTransport::connectAndDiscover(const char* ip, uint16_t port, uint32_t ssrc, std::string& out_ext_ip, uint16_t& out_ext_port) {
    if (!ip || !*ip) return false;
    std::lock_guard life(lifecycle_mtx_);
    // Close ONLY UDP socket & RX thread — preserve pre-populated DAVE recognizedUsers & video_ssrc_!
    closeTransportLocked();
    ssrc_.store(ssrc);

    SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (s == INVALID_SOCKET) return false;

    DWORD timeoutMs = 350;
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&timeoutMs), sizeof(timeoutMs));
    // Large send/receive buffers absorb 4K IDR bursts (hundreds of packets) instead of stalling the encoder thread
    int sockBuf = 4 * 1024 * 1024;
    setsockopt(s, SOL_SOCKET, SO_SNDBUF, reinterpret_cast<const char*>(&sockBuf), sizeof(sockBuf));
    setsockopt(s, SOL_SOCKET, SO_RCVBUF, reinterpret_cast<const char*>(&sockBuf), sizeof(sockBuf));

    sockaddr_in rem{};
    rem.sin_family = AF_INET;
    rem.sin_port = htons(port);
    if (inet_pton(AF_INET, ip, &rem.sin_addr) != 1) {
        closesocket(s);
        return false;
    }

    uint8_t req[74]{};
    putBE16(req + 0, 0x0001);
    putBE16(req + 2, 70);
    putBE32(req + 4, ssrc);

    LARGE_INTEGER freq{}, t0{}, t1{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);

    const bool isWan = !p2p::isPrivateIpv4Addr(rem);

    // Phase 1: Pure Discord IP Discovery (no STUN interference before Discord so Zapret/DPI-desync & symmetric NAT work cleanly!)
    if (sendto(s, reinterpret_cast<const char*>(req), sizeof(req), 0,
               reinterpret_cast<sockaddr*>(&rem), sizeof(rem)) != sizeof(req)) {
        closesocket(s);
        return false;
    }

    uint8_t resp[128]{};
    bool discOk = false;
    int64_t deadlineMs = steadyMs() + (isWan ? 3200 : 1500);
    while (steadyMs() < deadlineMs) {
        sockaddr_in from{};
        int fromLen = sizeof(from);
        int n = recvfrom(s, reinterpret_cast<char*>(resp), sizeof(resp), 0,
                         reinterpret_cast<sockaddr*>(&from), &fromLen);
        if (n < 0) {
            sendto(s, reinterpret_cast<const char*>(req), sizeof(req), 0,
                   reinterpret_cast<sockaddr*>(&rem), sizeof(rem));
            continue;
        }
        if (from.sin_addr.s_addr == rem.sin_addr.s_addr &&
            from.sin_port == rem.sin_port &&
            n >= 74 && getBE16(resp) == 0x0002 && getBE32(resp + 4) == ssrc) {
            QueryPerformanceCounter(&t1);
            discOk = true;
            break;
        }
    }

    if (discOk) {
        ping_ms_.store(int32_t((t1.QuadPart - t0.QuadPart) * 1000 / std::max<LONGLONG>(1, freq.QuadPart)));
        char ipBuf[65]{};
        std::memcpy(ipBuf, resp + 8, 64);
        out_ext_ip = ipBuf;
        out_ext_port = getBE16(resp + 72);
    } else {
        // Phase 2: ISP DPI / Zapret blocked 0x0001 IP Discovery -> fall back to STUN XOR-MAPPED-ADDRESS or bound local port
        // so OP 1 SELECT_PROTOCOL still succeeds and encrypted XChaCha20 RTP punches through NAT!
        bool stunOk = false;
        if (isWan) {
            p2p::sendCloudflareStunReq(s);
            int64_t stunDead = steadyMs() + 1200;
            while (steadyMs() < stunDead) {
                sockaddr_in from{};
                int fromLen = sizeof(from);
                int n = recvfrom(s, reinterpret_cast<char*>(resp), sizeof(resp), 0,
                                 reinterpret_cast<sockaddr*>(&from), &fromLen);
                if (n < 0) { p2p::sendCloudflareStunReq(s); continue; }
                if (from.sin_addr.s_addr == rem.sin_addr.s_addr &&
                    from.sin_port == rem.sin_port &&
                    n >= 74 && getBE16(resp) == 0x0002 && getBE32(resp + 4) == ssrc) {
                    char ipBuf[65]{};
                    std::memcpy(ipBuf, resp + 8, 64);
                    out_ext_ip = ipBuf;
                    out_ext_port = getBE16(resp + 72);
                    stunOk = true;
                    break;
                }
                std::string stIp;
                uint16_t stPort = 0;
                if (p2p::tryParseStunXorMapped(resp, n, &stIp, &stPort) && stPort != 0) {
                    out_ext_ip = stIp;
                    out_ext_port = stPort;
                    stunOk = true;
                    break;
                }
            }
        }
        if (!stunOk) {
            sockaddr_in loc{};
            int locLen = sizeof(loc);
            getsockname(s, reinterpret_cast<sockaddr*>(&loc), &locLen);
            out_ext_ip = "0.0.0.0";
            out_ext_port = ntohs(loc.sin_port);
            if (out_ext_port == 0) out_ext_port = 50000;
        }
        ping_ms_.store(50);
    }

    // 2000ms idle recvfrom timeout eliminates 66Hz kernel wakeups when voice channel is silent (closesocket wakes immediately on stop!)
    DWORD rxTimeout = has_p2p_peer_.load() ? 400 : 2000;
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&rxTimeout), sizeof(rxTimeout));
    ULONG flowId = 0;
    optimizeUdpSocket(s, false, &rem, &flowId);

    {
        std::lock_guard lk(tx_mtx_);
        sock_ = s;
        qos_flow_id_ = flowId;
        remote_ = rem;
        audio_seq_ = 0;
        video_seq_ = 0;
        nonce_counter_ = 1;
        last_audio_ts_ = 0;
        has_audio_ts_ = false;
    }

    connected_.store(true);
    running_.store(true);
    rx_thread_ = std::thread([this] { rxLoop(); });
    pace_run_.store(true);
    pace_thread_ = std::thread([this] { pacerLoop(); });
    return true;
}

void VoiceTransport::setKey(const uint8_t key[32], bool use_xchacha_rtpsize) {
    if (!key) return;
    {
        std::lock_guard lk(key_mtx_);
        std::memcpy(key_, key, 32);
        use_xchacha_ = use_xchacha_rtpsize;
        has_key_.store(true);
    }
    // Discord Voice spec: immediately send 5 Opus silence frames (0xF8, 0xFF, 0xFE)
    // so Discord's SFU binds our real NAT ip:port and starts forwarding remote audio immediately!
    static constexpr uint8_t kSilence[3] = { 0xF8, 0xFF, 0xFE };
    for (int i = 0; i < 5; ++i) {
        sendOpus(kSilence, 3, 960);
    }
}

void VoiceTransport::setP2pPeer(const char* ip, uint16_t port, bool allow_direct_tx) {
    std::lock_guard lk(tx_mtx_);
    allow_p2p_tx_.store(allow_direct_tx);
    if (!ip || !*ip || port == 0) {
        has_p2p_peer_.store(false);
        last_p2p_rx_ms_.store(0);
        if (sock_ != INVALID_SOCKET) {
            DWORD rto = 2000;
            setsockopt(sock_, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&rto), sizeof(rto));
        }
        return;
    }
    sockaddr_in cand{};
    cand.sin_family = AF_INET;
    cand.sin_port = htons(port);
    if (inet_pton(AF_INET, ip, &cand.sin_addr) == 1) {
        if (!has_p2p_peer_.load() || p2p_peer_.sin_addr.s_addr != cand.sin_addr.s_addr || p2p_peer_.sin_port != cand.sin_port) {
            p2p_peer_ = cand;
            has_p2p_peer_.store(true);
            if (sock_ != INVALID_SOCKET) {
                DWORD rto = 400;
                setsockopt(sock_, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&rto), sizeof(rto));
            }
        }
    }
}

bool VoiceTransport::isP2pDirect() const {
    if (!allow_p2p_tx_.load() || !has_p2p_peer_.load()) return false;
    int64_t last = last_p2p_rx_ms_.load();
    return last > 0 && (steadyMs() - last < 8000);
}

void VoiceTransport::disconnect() {
    std::lock_guard life(lifecycle_mtx_);
    disconnectLocked();
}

void VoiceTransport::closeTransportLocked() {
    running_.store(false);
    connected_.store(false);
    has_key_.store(false);
    has_p2p_peer_.store(false);
    allow_p2p_tx_.store(false);
    last_p2p_rx_ms_.store(0);

    // Wake recvfrom cleanly BEFORE joining rx_thread_, then close socket AFTER join (zero handle-reuse UB!)
    {
        std::lock_guard lk(tx_mtx_);
        if (sock_ != INVALID_SOCKET) shutdown(sock_, SD_BOTH);
    }
    if (rx_thread_.joinable()) rx_thread_.join();
    stopPacer();

    {
        std::lock_guard lk(tx_mtx_);
        rtx_ring_.clear();
        rtx_ring_.shrink_to_fit();
        if (sock_ != INVALID_SOCKET) {
            removeUdpQosFlow(sock_, qos_flow_id_);
            closesocket(sock_);
            sock_ = INVALID_SOCKET;
        }
        has_audio_ts_ = false;
    }
    {
        std::lock_guard lk(video_mtx_);
        cached_sps_.clear();
        cached_pps_.clear();
    }
    tx_pkts_.store(0);
    audio_tx_pkts_.store(0);
    video_tx_pkts_.store(0);
    rx_pkts_.store(0);
    pli_rx_.store(0);
    nack_rx_.store(0);
    rtx_tx_.store(0);
    rtx_miss_.store(0);
    send_fail_.store(0);
    nack_unique_.store(0);
    pacer_drops_.store(0);
    remb_kbps_.store(0);
}

void VoiceTransport::stopPacer() {
    pace_run_.store(false);
    pace_cv_.notify_all();
    if (pace_thread_.joinable()) pace_thread_.join();
    std::lock_guard lk(pace_mtx_);
    pace_q_.clear();
    pace_q_bytes_ = 0;
}

int32_t VoiceTransport::pacerQueueMs() const {
    std::lock_guard lk(pace_mtx_);
    int64_t bps = std::max<int64_t>(pacing_bps_.load(), 1);
    return int32_t(int64_t(pace_q_bytes_) * 8000 / bps);
}

// Token-bucket pacer: video and RTX packets leave at pacing_bps_ (2.5x the encoder target, like WebRTC's pacer)
// so a 4K keyframe (hundreds of packets) no longer hits the uplink / SFU policer as one line-rate burst.
void VoiceTransport::pacerLoop() {
    timeBeginPeriod(1);
    double budget = 0.0;
    auto last = std::chrono::steady_clock::now();
    PacedPkt pkt;
    while (pace_run_.load()) {
        std::unique_lock lk(pace_mtx_);
        if (pace_q_.empty()) {
            pace_cv_.wait_for(lk, std::chrono::milliseconds(20));
            continue;
        }
        auto now = std::chrono::steady_clock::now();
        double dt = std::chrono::duration<double>(now - last).count();
        last = now;
        double rate = double(pacing_bps_.load()) / 8.0; // bytes per second
        budget = std::min(budget + dt * rate, rate * 0.005 + 2400.0); // at most ~5 ms of burst
        while (!pace_q_.empty() && budget > 0.0) {
            pkt = pace_q_.front();
            pace_q_.pop_front();
            pace_q_bytes_ -= std::min<size_t>(pace_q_bytes_, pkt.len);
            budget -= double(pkt.len) + 48.0;
            lk.unlock();
            {
                std::lock_guard tl(tx_mtx_);
                sendEncryptedRtpLocked(pkt.pt, pkt.seq, pkt.ts, pkt.ssrc, pkt.marker, pkt.data, pkt.len);
            }
            lk.lock();
        }
        bool more = !pace_q_.empty();
        lk.unlock();
        if (more) Sleep(1);
    }
    timeEndPeriod(1);
}

void VoiceTransport::disconnectLocked() {
    closeTransportLocked();
    std::lock_guard lk(dave_mtx_);
    daveDestroyLocked();
}

bool VoiceTransport::sendEncryptedRtpLocked(uint8_t payload_type, uint16_t seq, uint32_t ts, uint32_t ssrc, bool marker, const uint8_t* payload, int len) {
    if (!isReady() || sock_ == INVALID_SOCKET || !payload || len <= 0 || len > 1350) return false;

    uint8_t localKey[32];
    bool useXchacha = true;
    {
        std::lock_guard klk(key_mtx_);
        std::memcpy(localKey, key_, 32);
        useXchacha = use_xchacha_;
    }

    uint8_t pkt[1500]{};
    pkt[0] = 0x80;
    pkt[1] = uint8_t((marker ? 0x80 : 0x00) | (payload_type & 0x7F));
    putBE16(pkt + 2, seq);
    putBE32(pkt + 4, ts);
    putBE32(pkt + 8, ssrc);

    uint32_t ctr = nonce_counter_++;
    int totalLen = 0;

    if (useXchacha) {
        uint8_t nonce[24]{};
        std::memcpy(nonce, &ctr, 4);
        unsigned long long clen = 0;
        if (crypto_aead_xchacha20poly1305_ietf_encrypt(
                pkt + 12, &clen,
                payload, size_t(len),
                pkt, 12,
                nullptr, nonce, localKey) != 0) {
            return false;
        }
        std::memcpy(pkt + 12 + clen, &ctr, 4);
        totalLen = int(12 + clen + 4);
    } else {
        uint8_t nonce[24]{};
        std::memcpy(nonce, &ctr, 4);
        if (crypto_secretbox_easy(pkt + 12, payload, size_t(len), nonce, localKey) != 0) return false;
        std::memcpy(pkt + 12 + len + crypto_secretbox_MACBYTES, &ctr, 4);
        totalLen = 12 + len + crypto_secretbox_MACBYTES + 4;
    }

    const sockaddr_in* dstAddr = &remote_;
    if (allow_p2p_tx_.load() && has_p2p_peer_.load()) {
        int64_t lastP2p = last_p2p_rx_ms_.load();
        if (lastP2p > 0 && (steadyMs() - lastP2p < 8000)) {
            dstAddr = &p2p_peer_;
        }
    }
    int sent = sendto(sock_, reinterpret_cast<const char*>(pkt), totalLen, 0,
                      reinterpret_cast<const sockaddr*>(dstAddr), sizeof(sockaddr_in));
    if (sent == totalLen) {
        tx_pkts_.fetch_add(1);
        if (payload_type == 120) audio_tx_pkts_.fetch_add(1);
        else if (payload_type == 101 || payload_type == 103) video_tx_pkts_.fetch_add(1);
        return true;
    }
    send_fail_.fetch_add(1);
    return false;
}

bool VoiceTransport::sendOpus(const uint8_t* opus, int len, uint32_t timestamp) {
    if (!opus || len <= 0 || !isReady()) return false;
    uint32_t mySsrc = ssrc_.load();

    std::vector<uint8_t> daveBuf;
    const uint8_t* payload = opus;
    int payloadLen = len;

    // Apply DAVE E2EE media encryption when active (silence frame 0xF8,0xFF,0xFE stays unencrypted per spec)
    if (!isSilenceFrame(opus, len)) {
        std::lock_guard lk(dave_mtx_);
        if (dave_enc_ && dave_proto_ver_ > 0 && !daveEncryptorIsPassthroughMode(dave_enc_)) {
            if (!daveEncryptorHasKeyRatchet(dave_enc_)) return false; // NEVER leak plaintext when DAVE is mandated!
            size_t maxOut = daveEncryptorGetMaxCiphertextByteSize(dave_enc_, DAVE_MEDIA_TYPE_AUDIO, size_t(len));
            daveBuf.resize(std::max(maxOut, size_t(len) + 64));
            size_t written = 0;
            if (daveEncryptorEncrypt(dave_enc_, DAVE_MEDIA_TYPE_AUDIO, mySsrc, opus, size_t(len),
                                     daveBuf.data(), daveBuf.size(), &written) != DAVE_ENCRYPTOR_RESULT_CODE_SUCCESS || written == 0) {
                return false;
            }
            payload = daveBuf.data();
            payloadLen = int(written);
        }
    }

    std::lock_guard lk(tx_mtx_);
    // Keep RTP audio timestamps strictly monotonic even across sendSilenceFrames() & 32-bit wraparound!
    if (has_audio_ts_ && int32_t(timestamp - last_audio_ts_) <= 0) {
        timestamp = last_audio_ts_ + 960;
    }
    last_audio_ts_ = timestamp;
    has_audio_ts_ = true;
    return sendEncryptedRtpLocked(120, audio_seq_++, timestamp, mySsrc, false, payload, payloadLen);
}

void VoiceTransport::sendSilenceFrames() {
    if (!isReady()) return;
    static const uint8_t kSilence[3] = { 0xF8, 0xFF, 0xFE };
    uint32_t mySsrc = ssrc_.load();
    std::lock_guard lk(tx_mtx_);
    for (int i = 0; i < 5; ++i) {
        last_audio_ts_ = has_audio_ts_ ? (last_audio_ts_ + 960) : 960;
        has_audio_ts_ = true;
        sendEncryptedRtpLocked(120, audio_seq_++, last_audio_ts_, mySsrc, false, kSilence, 3);
    }
}

void VoiceTransport::storeRtxPacketLocked(uint16_t seq, uint32_t ts, uint32_t video_ssrc, bool marker, const uint8_t* payload, int len) {
    if (!payload || len <= 0 || len > 1152) return;
    if (rtx_ring_.empty()) rtx_ring_.resize(kRtxRingSize);
    auto& slot = rtx_ring_[seq & (kRtxRingSize - 1)];
    slot.seq = seq;
    slot.len = uint16_t(len);
    slot.ts = ts;
    slot.video_ssrc = video_ssrc;
    slot.marker = marker;
    slot.valid = true;
    slot.nacked = false;
    slot.sent_ms = steadyMs();
    slot.rtx_ms = 0;
    std::memcpy(slot.data, payload, size_t(len));
}

void VoiceTransport::retransmitRtxSeqs(const std::vector<uint16_t>& seqs) {
    if (!isReady() || seqs.empty()) return;
    // Under congestion retransmissions only add fuel: skip RTX while >250 ms of video is already queued
    if (pacerQueueMs() > 250) { rtx_miss_.fetch_add(int32_t(seqs.size())); return; }
    std::vector<PacedPkt> out;
    out.reserve(seqs.size());
    {
        std::lock_guard lk(tx_mtx_);
        if (rtx_ring_.empty()) return;
        int64_t now = steadyMs();
        for (uint16_t seq : seqs) {
            auto& slot = rtx_ring_[seq & (kRtxRingSize - 1)];
            if (!slot.valid || slot.seq != seq || slot.video_ssrc == 0 || slot.len == 0) { rtx_miss_.fetch_add(1); continue; }
            if (!slot.nacked) { slot.nacked = true; nack_unique_.fetch_add(1); }
            // Too old to help the decoder, or already resent within ~one RTT: skip
            if (now - slot.sent_ms > 1500 || (slot.rtx_ms != 0 && now - slot.rtx_ms < 120)) continue;
            slot.rtx_ms = now;
            rtx_tx_.fetch_add(1);
            PacedPkt p;
            p.pt = 102; // RFC 4588 RTX, rtx_ssrc = video_ssrc + 1
            p.rtx = true;
            p.seq = rtx_seq_++;
            p.ts = slot.ts;
            p.ssrc = slot.video_ssrc + 1;
            p.marker = slot.marker;
            p.data[0] = uint8_t((seq >> 8) & 0xFF);
            p.data[1] = uint8_t(seq & 0xFF);
            std::memcpy(p.data + 2, slot.data, slot.len);
            p.len = uint16_t(slot.len + 2);
            out.push_back(p);
        }
    }
    if (out.empty()) return;
    {
        std::lock_guard pl(pace_mtx_);
        // RTX jumps the queue: a lost packet blocks the viewer's decoder, new frames cannot help until it arrives
        for (auto it = out.rbegin(); it != out.rend(); ++it) {
            pace_q_.push_front(*it);
            pace_q_bytes_ += it->len;
        }
    }
    pace_cv_.notify_one();
}

bool VoiceTransport::sendH264Nalu(const uint8_t* nalu, int len, uint32_t video_ssrc, uint32_t timestamp, bool marker) {
    if (!isReady() || !nalu || len <= 0) return false;
    constexpr int kMaxPayload = 1100; // MTU-safe even over PPPoE/VPN (zero IP fragmentation)
    auto enqueue = [&](uint16_t seq, bool mk, const uint8_t* data, int n) {
        PacedPkt p;
        p.pt = 101;
        p.seq = seq;
        p.ts = timestamp;
        p.ssrc = video_ssrc;
        p.marker = mk;
        p.len = uint16_t(n);
        std::memcpy(p.data, data, size_t(n));
        std::lock_guard pl(pace_mtx_);
        pace_q_.push_back(p);
        pace_q_bytes_ += size_t(n);
    };
    // Queue overflow (more than ~600 ms of video waiting): the link cannot carry this bitrate. Drop the backlog
    // and ask for a keyframe instead of letting latency grow without bound.
    {
        bool overflow = false;
        {
            std::lock_guard pl(pace_mtx_);
            int64_t bps = std::max<int64_t>(pacing_bps_.load(), 1);
            if (int64_t(pace_q_bytes_) * 8000 / bps > 600) {
                for (auto& q : pace_q_) {
                    if (q.pt == 101) {
                        std::lock_guard tl(tx_mtx_);
                        if (!rtx_ring_.empty()) {
                            auto& s = rtx_ring_[q.seq & (kRtxRingSize - 1)];
                            if (s.seq == q.seq) s.valid = false;
                        }
                    }
                }
                pace_q_.clear();
                pace_q_bytes_ = 0;
                overflow = true;
            }
        }
        if (overflow) {
            pacer_drops_.fetch_add(1);
            std::function<void()> cb;
            { std::lock_guard clk(cb_mtx_); cb = pli_cb_; }
            if (cb) cb();
        }
    }
    if (len <= kMaxPayload) {
        uint16_t seq;
        {
            std::lock_guard lk(tx_mtx_);
            seq = video_seq_++;
            storeRtxPacketLocked(seq, timestamp, video_ssrc, marker, nalu, len);
        }
        enqueue(seq, marker, nalu, len);
        pace_cv_.notify_one();
        return true;
    }
    uint8_t naluHdr = nalu[0];
    uint8_t fuInd = (naluHdr & 0xE0) | 28;
    uint8_t naluType = naluHdr & 0x1F;
    int offset = 1;
    uint8_t frag[kMaxPayload + 2];
    int burst = 0;
    int totalFrags = (len - 1 + (kMaxPayload - 3)) / (kMaxPayload - 2);
    while (offset < len) {
        int chunk = std::min(kMaxPayload - 2, len - offset);
        bool first = (offset == 1);
        bool last = (offset + chunk >= len);
        frag[0] = fuInd;
        frag[1] = uint8_t((first ? 0x80 : 0x00) | (last ? 0x40 : 0x00) | naluType);
        std::memcpy(frag + 2, nalu + offset, size_t(chunk));
        uint16_t seq;
        {
            std::lock_guard lk(tx_mtx_);
            seq = video_seq_++;
            storeRtxPacketLocked(seq, timestamp, video_ssrc, marker && last, frag, chunk + 2);
        }
        enqueue(seq, marker && last, frag, chunk + 2);
        offset += chunk;
    }
    (void)burst; (void)totalFrags;
    pace_cv_.notify_one();
    return true;
}

bool VoiceTransport::sendH264AccessUnit(const uint8_t* annexb, int len, uint32_t video_ssrc, uint32_t timestamp) {
    if (!isReady() || !annexb || len < 4 || video_ssrc == 0) return false;

    // 1. Scan raw Annex-B NALUs to cache SPS(7) and PPS(8) separately so PPS-only frames never wipe SPS!
    bool hasSps = false, hasPps = false, hasIdr = false;
    std::vector<uint8_t> newSps, newPps;
    {
        int p = 0;
        while (p + 3 < len) {
            int sc = 0;
            if (annexb[p] == 0 && annexb[p + 1] == 0 && annexb[p + 2] == 1) sc = 3;
            else if (p + 4 <= len && annexb[p] == 0 && annexb[p + 1] == 0 && annexb[p + 2] == 0 && annexb[p + 3] == 1) sc = 4;
            if (sc == 0) { p++; continue; }
            int s = p + sc, nx = s;
            while (nx + 3 < len) {
                if (annexb[nx] == 0 && annexb[nx + 1] == 0 &&
                    (annexb[nx + 2] == 1 || (nx + 3 < len && annexb[nx + 2] == 0 && annexb[nx + 3] == 1))) break;
                nx++;
            }
            if (nx + 3 >= len) nx = len;
            if (nx > s) {
                uint8_t nt = annexb[s] & 0x1F;
                if (nt == 7) {
                    hasSps = true;
                    newSps.assign({0, 0, 0, 1});
                    newSps.insert(newSps.end(), annexb + s, annexb + nx);
                } else if (nt == 8) {
                    hasPps = true;
                    newPps.assign({0, 0, 0, 1});
                    newPps.insert(newPps.end(), annexb + s, annexb + nx);
                } else if (nt == 5) {
                    hasIdr = true;
                }
            }
            p = nx;
        }
    }

    std::vector<uint8_t> fullAu;
    const uint8_t* rawPtr = annexb;
    int rawLen = len;
    {
        std::lock_guard lk(video_mtx_);
        if (!newSps.empty()) cached_sps_ = std::move(newSps);
        if (!newPps.empty()) cached_pps_ = std::move(newPps);
        if (hasIdr && (!hasSps || !hasPps) && !cached_sps_.empty() && !cached_pps_.empty()) {
            fullAu.reserve(cached_sps_.size() + cached_pps_.size() + size_t(len));
            if (!hasSps) fullAu.insert(fullAu.end(), cached_sps_.begin(), cached_sps_.end());
            if (!hasPps) fullAu.insert(fullAu.end(), cached_pps_.begin(), cached_pps_.end());
            fullAu.insert(fullAu.end(), annexb, annexb + len);
            rawPtr = fullAu.data();
            rawLen = int(fullAu.size());
        }
    }

    // 2. DAVE E2EE Video Frame Encryption (NEVER transmit plaintext or prematurely switch ratchet before OP 22!)
    const uint8_t* data = rawPtr;
    int curLen = rawLen;
    std::vector<uint8_t> daveBuf;
    {
        std::lock_guard lk(dave_mtx_);
        if (dave_enc_ && dave_proto_ver_ > 0 && !daveEncryptorIsPassthroughMode(dave_enc_)) {
            if (!daveEncryptorHasKeyRatchet(dave_enc_)) return false;
            size_t maxOut = daveEncryptorGetMaxCiphertextByteSize(dave_enc_, DAVE_MEDIA_TYPE_VIDEO, size_t(rawLen));
            daveBuf.resize(std::max(maxOut, size_t(rawLen) + 256));
            size_t written = 0;
            if (daveEncryptorEncrypt(dave_enc_, DAVE_MEDIA_TYPE_VIDEO, video_ssrc, rawPtr, size_t(rawLen),
                                     daveBuf.data(), daveBuf.size(), &written) != DAVE_ENCRYPTOR_RESULT_CODE_SUCCESS || written == 0) {
                return false;
            }
            data = daveBuf.data();
            curLen = int(written);
        }
    }

    // 3. Collect all non-empty NALUs first so marker=true ALWAYS lands on the actual final non-empty NALU!
    std::vector<std::pair<int, int>> nalus;
    nalus.reserve(8);
    int pos = 0;
    while (pos + 3 < curLen) {
        int scLen = 0;
        if (data[pos] == 0 && data[pos + 1] == 0 && data[pos + 2] == 1) scLen = 3;
        else if (pos + 4 <= curLen && data[pos] == 0 && data[pos + 1] == 0 && data[pos + 2] == 0 && data[pos + 3] == 1) scLen = 4;
        if (scLen == 0) { pos++; continue; }
        int start = pos + scLen;
        int next = start;
        while (next + 3 < curLen) {
            if (data[next] == 0 && data[next + 1] == 0 &&
                (data[next + 2] == 1 || (next + 3 < curLen && data[next + 2] == 0 && data[next + 3] == 1))) {
                break;
            }
            next++;
        }
        if (next + 3 >= curLen) next = curLen;
        if (next > start) nalus.emplace_back(start, next - start);
        pos = next;
    }

    if (nalus.empty()) return false;
    for (size_t i = 0; i < nalus.size(); ++i) {
        bool isLast = (i + 1 == nalus.size());
        if (!sendH264Nalu(data + nalus[i].first, nalus[i].second, video_ssrc, timestamp, isLast)) {
            return false;
        }
    }
    return true;
}

bool VoiceTransport::decryptAndParseRtcp(const uint8_t* pkt, int n, const uint8_t key[32], bool use_xchacha,
                                         bool& outPli, std::vector<uint16_t>& outNacks, int32_t* outRembKbps) {
    outPli = false;
    outNacks.clear();
    if (!pkt || !key || n < 28) return false;
    if ((pkt[0] & 0xC0) != 0x80) return false;
    uint8_t ptFull = pkt[1];
    if (ptFull < 200 || ptFull > 207) return false;

    uint8_t nonce[24]{};
    std::memcpy(nonce, pkt + n - 4, 4);

    uint8_t rtcpBuf[2048]{};
    if (n > int(sizeof(rtcpBuf))) return false;
    std::memcpy(rtcpBuf, pkt, 8);

    unsigned long long plen = 0;
    int cipherLen = n - 8 - 4;
    bool ok = false;
    if (use_xchacha) {
        if (cipherLen < 16) return false;
        ok = crypto_aead_xchacha20poly1305_ietf_decrypt(
                 rtcpBuf + 8, &plen, nullptr,
                 pkt + 8, size_t(cipherLen),
                 pkt, 8,
                 nonce, key) == 0;
    } else {
        if (cipherLen < int(crypto_secretbox_MACBYTES)) return false;
        ok = crypto_secretbox_open_easy(rtcpBuf + 8, pkt + 8, size_t(cipherLen), nonce, key) == 0;
        plen = size_t(cipherLen - int(crypto_secretbox_MACBYTES));
    }
    if (!ok || plen < 4) return false;

    int totalLen = 8 + int(plen);
    // Walk compound RTCP sub-packets (SR=200 / RR=201 + PSFB=206 PLI/FIR + RTPFB=205 Generic NACK!)
    int off = 0;
    while (off + 4 <= totalLen) {
        if ((rtcpBuf[off] & 0xC0) != 0x80) break;
        uint8_t fmt = rtcpBuf[off] & 0x1F;
        uint8_t subPt = rtcpBuf[off + 1];
        int subBytes = (int(getBE16(rtcpBuf + off + 2)) + 1) * 4;
        if (subBytes <= 0 || off + subBytes > totalLen) break;
        if (subPt == 206 && (fmt == 1 || fmt == 4)) {
            outPli = true;
        } else if (subPt == 206 && fmt == 15 && subBytes >= 20 && outRembKbps &&
                   std::memcmp(rtcpBuf + off + 12, "REMB", 4) == 0) {
            // draft-alvestrand-rmcat-remb: 6-bit exponent + 18-bit mantissa = receiver's estimated max bitrate
            const uint8_t* b = rtcpBuf + off + 17;
            uint32_t exp = b[0] >> 2;
            uint64_t mant = (uint64_t(b[0] & 0x03) << 16) | (uint64_t(b[1]) << 8) | b[2];
            uint64_t bps = exp < 40 ? (mant << exp) : 0;
            if (bps > 0) *outRembKbps = int32_t(std::min<uint64_t>(bps / 1000, 2'000'000));
        } else if (subPt == 205 && fmt == 1 && subBytes >= 16) {
            // RFC 4585 Generic NACK: 12-byte header (sender + media SSRC), then 4-byte (PID, BLP) FCI entries
            for (int fci = off + 12; fci + 4 <= off + subBytes; fci += 4) {
                uint16_t pid = getBE16(rtcpBuf + fci);
                uint16_t blp = getBE16(rtcpBuf + fci + 2);
                outNacks.push_back(pid);
                for (int b = 0; b < 16; ++b) {
                    if (blp & uint16_t(1u << b)) outNacks.push_back(uint16_t(pid + 1 + b));
                }
                if (outNacks.size() >= 64) break;
            }
        }
        off += subBytes;
    }
    return true;
}

bool VoiceTransport::decryptAndCheckRtcpPli(const uint8_t* pkt, int n, const uint8_t key[32], bool use_xchacha) {
    bool pli = false;
    std::vector<uint16_t> nacks;
    return decryptAndParseRtcp(pkt, n, key, use_xchacha, pli, nacks) && pli;
}

void VoiceTransport::rxLoop() {
    HANDLE mm = boostRealtimeThread(L"Pro Audio");
    uint8_t buf[2048];
    uint8_t plain[2048];
    uint8_t daveOut[2048];
    int64_t lastKeepaliveMs = 0;
    int64_t lastP2pProbeMs = 0;

    while (running_.load()) {
        SOCKET s = INVALID_SOCKET;
        sockaddr_in rem{};
        sockaddr_in p2pRem{};
        bool wantP2p = has_p2p_peer_.load();
        {
            std::lock_guard lk(tx_mtx_);
            s = sock_;
            rem = remote_;
            p2pRem = p2p_peer_;
        }
        if (s == INVALID_SOCKET) break;

        // Periodic 12s UDP NAT keepalive so strict NATs never expire mapping while muted/idle!
        int64_t nowMs = steadyMs();
        if (has_key_.load() && nowMs - lastKeepaliveMs >= 12000) {
            lastKeepaliveMs = nowMs;
            uint8_t ka[8] = { 0x13, 0x37, 0xCA, 0xFE, 0, 0, 0, 1 };
            sendto(s, reinterpret_cast<const char*>(ka), sizeof(ka), 0,
                   reinterpret_cast<sockaddr*>(&rem), sizeof(rem));
        }

        // Direct P2P UDP Hole-Punching probe (every 450ms until locked, then every 3.5s keepalive)
        if (wantP2p && has_key_.load()) {
            int64_t interval = isP2pDirect() ? 3500 : 450;
            if (nowMs - lastP2pProbeMs >= interval) {
                lastP2pProbeMs = nowMs;
                uint8_t localKey[32];
                { std::lock_guard klk(key_mtx_); std::memcpy(localKey, key_, 32); }
                uint8_t probe[16];
                p2p::buildProbe(probe, 0x55, uint32_t(nowMs), localKey);
                sendto(s, reinterpret_cast<const char*>(probe), sizeof(probe), 0,
                       reinterpret_cast<sockaddr*>(&p2pRem), sizeof(p2pRem));
            }
        }

        sockaddr_in from{};
        int fromLen = sizeof(from);
        int n = recvfrom(s, reinterpret_cast<char*>(buf), sizeof(buf), 0,
                         reinterpret_cast<sockaddr*>(&from), &fromLen);
        if (n < 12 || !has_key_.load()) continue;

        uint8_t localKey[32];
        bool useXchacha = true;
        {
            std::lock_guard klk(key_mtx_);
            std::memcpy(localKey, key_, 32);
            useXchacha = use_xchacha_;
        }

        // Authenticated P2P Ping/Pong (0x55 / 0x56) -> locks direct 0-hop peer endpoint & measures real P2P RTT!
        if (n == 16 && buf[0] == 0xFC) {
            uint8_t pCmd = 0;
            uint32_t pTs = 0;
            if (p2p::verifyProbe(buf, n, localKey, pCmd, pTs)) {
                last_p2p_rx_ms_.store(steadyMs());
                {
                    std::lock_guard lk(tx_mtx_);
                    p2p_peer_ = from;
                    has_p2p_peer_.store(true);
                }
                if (pCmd == 0x55) {
                    uint8_t pong[16];
                    p2p::buildProbe(pong, 0x56, pTs, localKey);
                    sendto(s, reinterpret_cast<const char*>(pong), sizeof(pong), 0,
                           reinterpret_cast<sockaddr*>(&from), sizeof(from));
                } else if (pCmd == 0x56) {
                    int32_t rtt = int32_t(uint32_t(steadyMs()) - pTs);
                    if (rtt >= 0 && rtt < 2000) ping_ms_.store(std::max<int32_t>(1, rtt));
                }
            }
            continue;
        }

        bool isRelaySrc = (from.sin_addr.s_addr == rem.sin_addr.s_addr && from.sin_port == rem.sin_port);
        if (!isRelaySrc && !wantP2p) continue;

        uint8_t ptFull = buf[1];
        uint8_t pt = ptFull & 0x7F;
        // Authenticate & walk incoming encrypted compound RTCP (SR/RR + PSFB PT=206 PLI/FIR + RTPFB PT=205 NACK)
        if (ptFull >= 200 && ptFull <= 207) {
            bool gotPli = false;
            std::vector<uint16_t> nacks;
            int32_t rembK = 0;
            if (decryptAndParseRtcp(buf, n, localKey, useXchacha, gotPli, nacks, &rembK)) {
                if (rembK > 0) remb_kbps_.store(rembK);
                if (!nacks.empty()) {
                    nack_rx_.fetch_add(int32_t(nacks.size()));
                    retransmitRtxSeqs(nacks);
                }
                if (gotPli) {
                    pli_rx_.fetch_add(1);
                    std::function<void()> cb;
                    { std::lock_guard clk(cb_mtx_); cb = pli_cb_; }
                    if (cb) cb();
                }
            }
            continue;
        }
        if (n < 28 || (pt >= 72 && pt <= 79)) continue;

        uint8_t cc = buf[0] & 0x0F;
        bool ext = (buf[0] & 0x10) != 0;
        bool hasPad = (buf[0] & 0x20) != 0;
        uint16_t seq = getBE16(buf + 2);
        uint32_t ssrc = getBE32(buf + 8);
        uint8_t nonce[24]{};
        std::memcpy(nonce, buf + n - 4, 4);

        unsigned long long plen = 0;
        bool ok = false;
        int audioOff = 0;

        if (useXchacha) {
            int hdrLen = 12 + cc * 4;
            uint16_t extWords = 0;
            if (ext && n > hdrLen + 4) {
                extWords = getBE16(buf + hdrLen + 2);
                hdrLen += 4;
            }
            if (n <= hdrLen + 20) continue;
            int cipherLen = n - hdrLen - 4;
            ok = crypto_aead_xchacha20poly1305_ietf_decrypt(
                     plain, &plen, nullptr,
                     buf + hdrLen, size_t(cipherLen),
                     buf, size_t(hdrLen),
                     nonce, localKey) == 0;
            audioOff = ext ? int(extWords) * 4 : 0;
        } else {
            // Legacy xsalsa20_poly1305_lite: ONLY fixed 12B RTP header is unencrypted! CSRCs & ext header live inside ciphertext!
            int hdrLen = 12;
            if (n <= hdrLen + int(crypto_secretbox_MACBYTES) + 4) continue;
            int cipherLen = n - hdrLen - 4;
            ok = crypto_secretbox_open_easy(plain, buf + hdrLen, size_t(cipherLen), nonce, localKey) == 0;
            plen = size_t(cipherLen - crypto_secretbox_MACBYTES);
            if (ok) {
                audioOff = cc * 4;
                if (ext && audioOff + 4 <= int(plen)) {
                    uint16_t extWords = getBE16(plain + audioOff + 2);
                    audioOff += 4 + int(extWords) * 4;
                }
            }
        }
        if (!ok || plen == 0) continue;
        if (!isRelaySrc) {
            last_p2p_rx_ms_.store(steadyMs());
            std::lock_guard lk(tx_mtx_);
            p2p_peer_ = from;
        }

        // Strip RFC 3550 RTP Padding bytes if P bit (0x20) is set!
        if (hasPad && plen > 0) {
            int padLen = int(plain[plen - 1]);
            if (padLen > 0 && padLen <= int(plen)) plen -= size_t(padLen);
        }
        if (audioOff >= int(plen)) continue;

        const uint8_t* opusPtr = plain + audioOff;
        int opusLen = int(plen) - audioOff;

        // Decrypt DAVE E2EE audio frame if active — NEVER pass failed ciphertext to Opus!
        if (pt == 120) {
            bool silence = isSilenceFrame(opusPtr, opusLen);
            if (!silence) {
                std::lock_guard lk(dave_mtx_);
                if (dave_proto_ver_ > 0) {
                    bool decrypted = false;
                    auto itU = ssrc_to_user_.find(ssrc);
                    if (itU != ssrc_to_user_.end()) {
                        auto itD = user_decryptors_.find(itU->second);
                        if (itD != user_decryptors_.end() && itD->second) {
                            size_t written = 0;
                            if (daveDecryptorDecrypt(itD->second, DAVE_MEDIA_TYPE_AUDIO, opusPtr, size_t(opusLen),
                                                     daveOut, sizeof(daveOut), &written) == DAVE_DECRYPTOR_RESULT_CODE_SUCCESS && written > 0) {
                                opusPtr = daveOut;
                                opusLen = int(written);
                                decrypted = true;
                            }
                        }
                    }
                    // Fallback: if SSRC arrived before OP 5 SPEAKING, probe only ratcheted decryptors
                    // AND only cache ssrc_to_user_ if frame has DAVE magic trailer 0xFA,0xFA (prevents transition passthrough misbinding!)
                    if (!decrypted && itU == ssrc_to_user_.end()) {
                        const bool hasDaveTrailer = (opusLen >= 12 && opusPtr[opusLen - 2] == 0xFA && opusPtr[opusLen - 1] == 0xFA);
                        for (auto& [uid, dec] : user_decryptors_) {
                            if (!dec || !user_has_ratchet_[uid]) continue;
                            size_t written = 0;
                            if (daveDecryptorDecrypt(dec, DAVE_MEDIA_TYPE_AUDIO, opusPtr, size_t(opusLen),
                                                     daveOut, sizeof(daveOut), &written) == DAVE_DECRYPTOR_RESULT_CODE_SUCCESS && written > 0) {
                                if (hasDaveTrailer) ssrc_to_user_[ssrc] = uid;
                                opusPtr = daveOut;
                                opusLen = int(written);
                                decrypted = true;
                                break;
                            }
                        }
                    }
                    if (!decrypted) continue; // Drop undecryptable E2EE packet instead of screeching Opus!
                }
            }
        }

        rx_pkts_.fetch_add(1);
        if (pt == 120) {
            AudioRxCallback cb;
            { std::lock_guard clk(cb_mtx_); cb = rx_cb_; }
            if (cb) cb(ssrc, seq, opusPtr, opusLen);
        }
    }
    revertRealtimeThread(mm);
}

} // namespace fc
