#include "NoiseSuppressor.h"
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <immintrin.h>

namespace fc {

namespace {
constexpr float kPi = 3.14159265358979323846f;

// Safe bit-level finite check that works even under /fp:fast!
inline bool isFiniteFast(float x) {
    uint32_t bits = 0;
    std::memcpy(&bits, &x, sizeof(bits));
    return (bits & 0x7F800000u) != 0x7F800000u;
}

float calcRms(const float* p, int n) {
    if (n <= 0) return 0.0f;
    int i = 0;
    double s = 0.0;
#ifdef __AVX2__
    __m256 acc0 = _mm256_setzero_ps();
    __m256 acc1 = _mm256_setzero_ps();
    for (; i + 16 <= n; i += 16) {
        __m256 v0 = _mm256_loadu_ps(p + i);
        __m256 v1 = _mm256_loadu_ps(p + i + 8);
        acc0 = _mm256_fmadd_ps(v0, v0, acc0);
        acc1 = _mm256_fmadd_ps(v1, v1, acc1);
    }
    acc0 = _mm256_add_ps(acc0, acc1);
    alignas(32) float lanes[8];
    _mm256_store_ps(lanes, acc0);
    s = double(lanes[0]) + lanes[1] + lanes[2] + lanes[3] + lanes[4] + lanes[5] + lanes[6] + lanes[7];
#endif
    for (; i < n; ++i) s += double(p[i]) * double(p[i]);
    return float(std::sqrt(s / double(n)));
}

HMODULE tryLoadFromAppDir(const wchar_t* relSubpath) {
    wchar_t modPath[MAX_PATH]{};
    HMODULE self = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(&tryLoadFromAppDir), &self)) {
        return nullptr;
    }
    DWORD n = GetModuleFileNameW(self, modPath, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return nullptr;
    std::wstring dir(modPath, n);
    size_t slash = dir.find_last_of(L"\\/");
    if (slash == std::wstring::npos) return nullptr;
    std::wstring full = dir.substr(0, slash + 1) + relSubpath;
    return LoadLibraryExW(full.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
}
} // namespace

NoiseSuppressor::NoiseSuppressor() {
    // Periodic Hann window: w[n] + w[n + 256] == 1.000000 EXACTLY (zero COLA ripple!)
    for (int i = 0; i < kFft; ++i) {
        win_[i] = 0.5f * (1.0f - std::cos(2.0f * kPi * float(i) / float(kFft)));
    }
    // Precompute 512-pt radix-2 twiddle table once (zero cos/sin calls on audio thread!)
    for (int k = 0; k < kFft / 2; ++k) {
        float ang = -2.0f * kPi * float(k) / float(kFft);
        tw_cos_[k] = std::cos(ang);
        tw_sin_[k] = std::sin(ang);
    }
    out_fifo_.reserve(4096);
    reset();
    probeExternalPlugins();
}

NoiseSuppressor::~NoiseSuppressor() {
    if (rnnoise_state_ && rnnoise_destroy_) rnnoise_destroy_(rnnoise_state_);
    if (h_rnnoise_) FreeLibrary(h_rnnoise_);
}

void NoiseSuppressor::fft512(float* re, float* im, bool inverse) const {
    constexpr int N = kFft;
    for (int i = 1, j = 0; i < N; ++i) {
        int bit = N >> 1;
        for (; j & bit; bit >>= 1) j ^= bit;
        j ^= bit;
        if (i < j) {
            std::swap(re[i], re[j]);
            std::swap(im[i], im[j]);
        }
    }
    const float invSign = inverse ? -1.0f : 1.0f;
    for (int len = 2; len <= N; len <<= 1) {
        int half = len >> 1;
        int step = N / len;
        for (int i = 0; i < N; i += len) {
            for (int j = 0; j < half; ++j) {
                int twIdx = j * step;
                float wr = tw_cos_[twIdx];
                float wi = tw_sin_[twIdx] * invSign;
                int u = i + j;
                int v = u + half;
                float vr = re[v] * wr - im[v] * wi;
                float vi = re[v] * wi + im[v] * wr;
                re[v] = re[u] - vr;
                im[v] = im[u] - vi;
                re[u] += vr;
                im[u] += vi;
            }
        }
    }
    if (inverse) {
        constexpr float invN = 1.0f / float(N);
        for (int i = 0; i < N; ++i) {
            re[i] *= invN;
            im[i] *= invN;
        }
    }
}

void NoiseSuppressor::reset() {
    hpf_x1_ = hpf_x2_ = hpf_y1_ = hpf_y2_ = 0.0f;
    hpf2_x1_ = hpf2_x2_ = hpf2_y1_ = hpf2_y2_ = 0.0f;
    for (auto& n : notch_) n = {};
    shelf_low_ = {};
    deess_bp_ = {};
    deess_env_ = 0.0f;
    comp_env_ = 0.0f;
    fast_env_ = 0.0f;
    slow_env_ = 0.0f;
    click_atten_ = 1.0f;
    if (rnnoise_state_ && rnnoise_destroy_ && rnnoise_create_) {
        rnnoise_destroy_(rnnoise_state_);
        rnnoise_state_ = rnnoise_create_(nullptr);
    }
    std::memset(in_ring_, 0, sizeof(in_ring_));
    std::memset(out_ola_, 0, sizeof(out_ola_));
    ring_fill_ = kHop; // 256-sample prefill so first 256 inputs trigger frame 0 immediately
    // Pre-seed 256 zeros (5.33 ms constant lookahead latency) so ANY block size (480, 960, etc.) NEVER underflows!
    out_fifo_.assign(kHop, 0.0f);
    for (int k = 0; k < kBins; ++k) {
        noise_psd_[k] = 1e-6f;
        min_psd_[k] = 1e3f;
        prev_post_snr_[k] = 1.0f;
        prev_gain_[k] = 1.0f;
        smooth_gain_[k] = 1.0f;
        prev_mag_[k] = 0.0f;
    }
    noise_init_ = false;
    init_frames_ = 0;
    min_track_frames_ = 0;
    agc_env_ = 0.08f;
    agc_gain_ = 1.0f;
    gate_gain_ = 1.0f;
    gate_hang_ = 0;
}

void NoiseSuppressor::clearTelemetry() {
    raw_rms_.store(0.0f);
    clean_rms_.store(0.0f);
    nr_db_.store(0.0f);
    vad_prob_.store(0.0f);
    voice_active_.store(false);
}

void NoiseSuppressor::probeExternalPlugins() {
    // Only load verified external RNNoise DLL from FluxCord's own directory (prevents DLL search-order hijacking
    // and avoids fake-reporting unimplemented DFNet3/NvAFX DLLs).
    static const wchar_t* kRnnoiseRel[] = {
        L"plugins\\audio\\rnnoise.dll",
        L"rnnoise.dll",
        L"librnnoise.dll"
    };
    for (const wchar_t* rel : kRnnoiseRel) {
        h_rnnoise_ = tryLoadFromAppDir(rel);
        if (h_rnnoise_) break;
    }
    if (h_rnnoise_) {
        rnnoise_create_ = reinterpret_cast<RnnoiseCreateFn>(GetProcAddress(h_rnnoise_, "rnnoise_create"));
        rnnoise_destroy_ = reinterpret_cast<RnnoiseDestroyFn>(GetProcAddress(h_rnnoise_, "rnnoise_destroy"));
        rnnoise_process_ = reinterpret_cast<RnnoiseProcessFn>(GetProcAddress(h_rnnoise_, "rnnoise_process_frame"));
        if (rnnoise_create_ && rnnoise_destroy_ && rnnoise_process_) {
            rnnoise_state_ = rnnoise_create_(nullptr);
        }
        if (!rnnoise_state_) {
            FreeLibrary(h_rnnoise_);
            h_rnnoise_ = nullptr;
            rnnoise_create_ = nullptr;
            rnnoise_destroy_ = nullptr;
            rnnoise_process_ = nullptr;
        }
    }
}

int32_t NoiseSuppressor::availableBackendsMask() const {
    int32_t mask = 1; // Built-in COLA MMSE-LSA + KeyKill + Studio DSP always available
    if (rnnoise_state_) mask |= 2;
    return mask;
}

std::string NoiseSuppressor::activeBackendName() const {
    int32_t m = active_mode_.load();
    switch (m) {
        case FC_NOISE_OFF: return "Off (Bypass)";
        case FC_NOISE_STUDIO_DSP: return "Studio DSP (HPF+Gate+AGC)";
        case FC_NOISE_RNNOISE: return rnnoise_state_ ? "RNNoise Neural (DLL)" : "RNNoise-Lite COLA (48kHz)";
        case FC_NOISE_DEEPFILTERNET3: return "DeepFilter-COLA MMSE + KeyKill";
        case FC_NOISE_NVIDIA_BROADCAST: return "DeepFilter-COLA MMSE + KeyKill";
        case FC_NOISE_NUCLEAR: return "NUCLEAR Dual-Pass + Click Crusher";
        case FC_NOISE_KEYKILL_PRO: return "KeyKill Pro (Mechanical Switch Killer)";
        case FC_NOISE_FAN_HUM_KILLER: return "Fan & Hum Killer (Notch 50/60Hz + HPF)";
        case FC_NOISE_BROADCAST: return "Broadcast Radio (De-Esser + Warmth + Comp)";
        case FC_NOISE_VOICE_ISOLATE: return "Voice Isolate Max (Formant Focus)";
        case FC_NOISE_CRYO_GATE: return "CryoGate (Zero-Floor Spectral Gate)";
        default: return "Auto (COLA MMSE + Studio DSP)";
    }
}

void NoiseSuppressor::configure(int32_t mode, float strength, bool hpf, bool agc, float gate_db) {
    req_mode_.store(mode);
    strength_.store(std::clamp(strength, 0.0f, 1.0f));
    hpf_.store(hpf);
    agc_.store(agc);
    gate_db_.store(std::clamp(gate_db, -80.0f, -10.0f));
}

void NoiseSuppressor::process(float* pcm, int32_t count) {
    if (!pcm || count <= 0) return;

    // Sanitize incoming PCM against NaN/Inf from buggy virtual audio drivers so IIR/AGC state can NEVER poison!
    for (int i = 0; i < count; ++i) {
        if (!isFiniteFast(pcm[i])) pcm[i] = 0.0f;
        else pcm[i] = std::clamp(pcm[i], -4.0f, 4.0f);
    }

    float raw = calcRms(pcm, count);
    raw_rms_.store(raw);

    int32_t mode = req_mode_.load();
    if (mode == FC_NOISE_AUTO_BEST) {
        mode = rnnoise_state_ ? FC_NOISE_RNNOISE : FC_NOISE_DEEPFILTERNET3;
    }
    if (mode != prev_proc_mode_) {
        prev_proc_mode_ = mode;
        reset();
    }
    active_mode_.store(mode);

    if (mode == FC_NOISE_OFF) {
        clean_rms_.store(raw);
        nr_db_.store(0.0f);
        float rawDb = 20.0f * std::log10(std::max(raw, 1e-6f));
        bool act = rawDb > gate_db_.load();
        if (act) gate_hang_ = 25;
        else if (gate_hang_ > 0) gate_hang_--;
        voice_active_.store(gate_hang_ > 0);
        vad_prob_.store(act ? 1.0f : 0.0f);
        return;
    }

    // O(1) Ultra-Silence Fast-Path: when mic is deep below gate floor (>10dB margin) and gate is fully closed,
    // skip 4x 512-pt FFT/IFFT & transcendental math on 15 out of 16 silent frames (saves ~94% idle audio DSP CPU!)
    if (noise_init_ && gate_hang_ == 0 && gate_gain_ < 0.002f) {
        float rawDbFast = 20.0f * std::log10(std::max(raw, 1e-6f));
        if (rawDbFast < gate_db_.load() - 10.0f) {
            static thread_local uint32_t s_silentSkip = 0;
            if ((++s_silentSkip & 15u) != 0u) {
                std::memset(pcm, 0, sizeof(float) * size_t(count));
                gate_gain_ = 0.0f;
                clean_rms_.store(0.0f);
                vad_prob_.store(0.0f);
                voice_active_.store(false);
                nr_db_.store(raw > 1e-6f ? 30.0f : 0.0f);
                return;
            }
        }
    }

    float str = strength_.load();

    // 1. High-Pass Filter 80 Hz (2nd-order Butterworth @ 48 kHz)
    if (hpf_.load()) {
        constexpr float b0 = 0.9926236f, b1 = -1.9852472f, b2 = 0.9926236f;
        constexpr float a1 = -1.9851927f, a2 = 0.9853017f;
        for (int i = 0; i < count; ++i) {
            float x = pcm[i];
            float y = b0 * x + b1 * hpf_x1_ + b2 * hpf_x2_ - a1 * hpf_y1_ - a2 * hpf_y2_;
            if (!isFiniteFast(y)) { y = 0.0f; hpf_x1_ = hpf_x2_ = hpf_y1_ = hpf_y2_ = 0.0f; }
            hpf_x2_ = hpf_x1_; hpf_x1_ = x;
            hpf_y2_ = hpf_y1_; hpf_y1_ = y;
            pcm[i] = y;
        }
    }

    // 1b. Extra 50/60/100/120/150 Hz Notch Bank + 120 Hz HPF for Fan & Hum Killer
    if (mode == FC_NOISE_FAN_HUM_KILLER) {
        processNotchHumBank(pcm, count);
    }

    // 2. Neural / COLA Spectral Denoiser (each mode has its own DSP curve & transient/formant behavior!)
    if (mode == FC_NOISE_RNNOISE && rnnoise_state_ && rnnoise_process_) {
        float tmp[480];
        float vadSum = 0.0f;
        int frames = 0;
        for (int off = 0; off + 480 <= count; off += 480) {
            for (int i = 0; i < 480; ++i) tmp[i] = pcm[off + i] * 32768.0f;
            vadSum += rnnoise_process_(rnnoise_state_, tmp, tmp);
            // Output pure wet signal (avoids 10ms dry/wet comb filtering!)
            for (int i = 0; i < 480; ++i) {
                float wet = tmp[i] * (1.0f / 32768.0f);
                pcm[off + i] = isFiniteFast(wet) ? wet : 0.0f;
            }
            frames++;
        }
        if (frames > 0) vad_prob_.store(vadSum / float(frames));
    } else if (mode == FC_NOISE_STUDIO_DSP) {
        float rmsDb = 20.0f * std::log10(std::max(calcRms(pcm, count), 1e-6f));
        vad_prob_.store(std::clamp((rmsDb - gate_db_.load()) / 15.0f, 0.0f, 1.0f));
    } else {
        float effStr = (mode == FC_NOISE_RNNOISE) ? str * 0.75f
                     : (mode == FC_NOISE_NUCLEAR) ? std::clamp(str * 1.25f + 0.12f, 0.0f, 1.0f)
                     : (mode == FC_NOISE_CRYO_GATE) ? std::clamp(str * 1.15f + 0.08f, 0.0f, 1.0f)
                     : str;
        processSpectralMmse(pcm, count, effStr, mode);
    }

    // 2b. Time-domain Broadcast Radio chain (Warmth Low-Shelf + De-Esser + 3:1 Vocal Compressor)
    if (mode == FC_NOISE_BROADCAST) {
        processBroadcastTone(pcm, count);
    }

    // 3. Studio DSP: Single Smooth Noise Gate (500ms hang; ultra-tight for CryoGate/Nuclear) + Gentle AGC + Brickwall Limiter
    processStudioDsp(pcm, count, mode);

    float clean = calcRms(pcm, count);
    clean_rms_.store(clean);
    float nr = (raw > 1e-6f && clean > 1e-7f)
        ? std::max(0.0f, 20.0f * std::log10(raw / clean))
        : (raw > 1e-6f ? 30.0f : 0.0f);
    nr_db_.store(nr);
}

void NoiseSuppressor::processNotchHumBank(float* pcm, int32_t count) {
    // 1) Extra 120 Hz 2nd-order Butterworth HPF (kills desk thumps, AC rumble, wind pop)
    constexpr float hb0 = 0.9889542f, hb1 = -1.9779085f, hb2 = 0.9889542f;
    constexpr float ha1 = -1.9777865f, ha2 = 0.9780305f;
    for (int i = 0; i < count; ++i) {
        float x = pcm[i];
        float y = hb0 * x + hb1 * hpf2_x1_ + hb2 * hpf2_x2_ - ha1 * hpf2_y1_ - ha2 * hpf2_y2_;
        if (!isFiniteFast(y)) { y = 0.0f; hpf2_x1_ = hpf2_x2_ = hpf2_y1_ = hpf2_y2_ = 0.0f; }
        hpf2_x2_ = hpf2_x1_; hpf2_x1_ = x;
        hpf2_y2_ = hpf2_y1_; hpf2_y1_ = y;
        pcm[i] = y;
    }
    // 2) 5-band narrow Q=16 Notch bank at 50, 60, 100, 120, 150 Hz (eliminates mains hum & fan blade harmonics!)
    static constexpr float kFreqs[5] = { 50.0f, 60.0f, 100.0f, 120.0f, 150.0f };
    for (int b = 0; b < 5; ++b) {
        float w0 = 2.0f * kPi * kFreqs[b] / 48000.0f;
        float cw = std::cos(w0);
        float alpha = std::sin(w0) / (2.0f * 16.0f);
        float a0 = 1.0f + alpha;
        float b0 = 1.0f / a0;
        float b1 = (-2.0f * cw) / a0;
        float b2 = b0;
        float a1 = b1;
        float a2 = (1.0f - alpha) / a0;
        auto& st = notch_[b];
        for (int i = 0; i < count; ++i) {
            float x = pcm[i];
            float y = b0 * x + b1 * st.x1 + b2 * st.x2 - a1 * st.y1 - a2 * st.y2;
            if (!isFiniteFast(y)) { y = 0.0f; st = {}; }
            st.x2 = st.x1; st.x1 = x;
            st.y2 = st.y1; st.y1 = y;
            pcm[i] = y;
        }
    }
}

void NoiseSuppressor::processBroadcastTone(float* pcm, int32_t count) {
    // 1) Warm radio low-shelf (+3.5 dB @ 160 Hz, Q=0.707) + De-esser sidechain (6.5 kHz bandpass) + 3:1 vocal compressor
    constexpr float sb0 = 1.00462f, sb1 = -1.96935f, sb2 = 0.96561f;
    constexpr float sa1 = -1.96957f, sa2 = 0.97001f;
    // 6.5 kHz bandpass (Q=2.2) for sibilance detection
    constexpr float db0 = 0.1606f, db1 = 0.0f, db2 = -0.1606f;
    constexpr float da1 = -1.1068f, da2 = 0.6788f;

    for (int i = 0; i < count; ++i) {
        float x = pcm[i];
        // Low-shelf warmth
        float w = sb0 * x + sb1 * shelf_low_.x1 + sb2 * shelf_low_.x2 - sa1 * shelf_low_.y1 - sa2 * shelf_low_.y2;
        if (!isFiniteFast(w)) { w = x; shelf_low_ = {}; }
        shelf_low_.x2 = shelf_low_.x1; shelf_low_.x1 = x;
        shelf_low_.y2 = shelf_low_.y1; shelf_low_.y1 = w;

        // De-esser: attenuate sharp "S / SH / TS" spikes above 6 kHz
        float sib = db0 * w + db1 * deess_bp_.x1 + db2 * deess_bp_.x2 - da1 * deess_bp_.y1 - da2 * deess_bp_.y2;
        if (!isFiniteFast(sib)) { sib = 0.0f; deess_bp_ = {}; }
        deess_bp_.x2 = deess_bp_.x1; deess_bp_.x1 = w;
        deess_bp_.y2 = deess_bp_.y1; deess_bp_.y1 = sib;
        float absSib = std::fabs(sib);
        deess_env_ += (absSib - deess_env_) * (absSib > deess_env_ ? 0.08f : 0.004f);
        float deessGain = (deess_env_ > 0.035f) ? std::clamp(0.035f / deess_env_, 0.35f, 1.0f) : 1.0f;
        float s = w - sib * (1.0f - deessGain);

        // Smooth 3:1 Broadcast Vocal Compressor
        float absS = std::fabs(s);
        comp_env_ += (absS - comp_env_) * (absS > comp_env_ ? 0.015f : 0.0008f);
        float compGain = 1.18f;
        if (comp_env_ > 0.14f) {
            float over = comp_env_ / 0.14f;
            compGain *= std::pow(over, -0.66f); // 3:1 compression above -17 dBFS
        }
        pcm[i] = s * compGain;
    }
}

void NoiseSuppressor::processSpectralMmse(float* pcm, int32_t count, float strength, int32_t mode) {
    const bool isNuclear   = (mode == FC_NOISE_NUCLEAR);
    const bool isKeyKill   = (mode == FC_NOISE_KEYKILL_PRO);
    const bool isFanHum    = (mode == FC_NOISE_FAN_HUM_KILLER);
    const bool isIsolate   = (mode == FC_NOISE_VOICE_ISOLATE);
    const bool isCryo      = (mode == FC_NOISE_CRYO_GATE);
    const bool isBroadcast = (mode == FC_NOISE_BROADCAST);
    const bool keyboard_killer = (mode == FC_NOISE_DEEPFILTERNET3 || mode == FC_NOISE_NVIDIA_BROADCAST || isNuclear || isKeyKill || isIsolate);

    // Time-domain mechanical click / transient crusher pre-stage for Nuclear & KeyKill Pro
    if (isNuclear || isKeyKill) {
        const float spikeRatio = isKeyKill ? 3.2f : 2.8f;
        const float crushFloor = isNuclear ? 0.06f : 0.14f;
        for (int i = 0; i < count; ++i) {
            float a = std::fabs(pcm[i]);
            fast_env_ += (a - fast_env_) * (a > fast_env_ ? 0.35f : 0.02f);
            slow_env_ += (a - slow_env_) * (a > slow_env_ ? 0.004f : 0.0008f);
            bool transient = (fast_env_ > slow_env_ * spikeRatio + 0.018f) && (vad_prob_.load() < 0.45f);
            float targetAtten = transient ? crushFloor : 1.0f;
            click_atten_ += (targetAtten - click_atten_) * (targetAtten < click_atten_ ? 0.45f : 0.025f);
            pcm[i] *= click_atten_;
        }
    }

    float re[kFft], im[kFft];
    float targetG[kBins];
    float vadAcc = 0.0f;
    int hops = 0;
    constexpr float kPowerNorm = 1.0f / float(kFft); // Normalize unscaled FFT power so loud ambient mics never saturate cap!

    const float overSub = isNuclear ? 2.35f : isCryo ? 1.85f : isFanHum ? 1.65f : isIsolate ? 1.55f : isBroadcast ? 1.15f : 1.0f;
    const float minFloor = isCryo ? 0.0f : isNuclear ? 0.008f : isIsolate ? 0.025f : isFanHum ? 0.04f : 0.08f;

    for (int i = 0; i < count; ++i) {
        in_ring_[ring_fill_++] = pcm[i];
        if (ring_fill_ == kFft) {
            for (int n = 0; n < kFft; ++n) {
                re[n] = in_ring_[n] * win_[n];
                im[n] = 0.0f;
            }
            fft512(re, im, false);

            float speechSnrSum = 0.0f;
            float highFlux = 0.0f;
            float speechFlux = 0.0f;
            min_track_frames_++;
            for (int k = 1; k < kBins; ++k) {
                float mag2 = (re[k] * re[k] + im[k] * im[k]) * kPowerNorm + 1e-12f;
                float mag = std::sqrt(mag2);
                if (mag2 < min_psd_[k]) min_psd_[k] = mag2;
                if (!noise_init_) {
                    // With kPowerNorm = 1/512, 1e-4f ~= -40 dBFS per bin: tracks loud ambient hiss without learning voice!
                    float capped = std::min(mag2, isNuclear || isFanHum ? 4e-4f : 1e-4f);
                    noise_psd_[k] = (noise_psd_[k] * float(init_frames_) + capped) / float(init_frames_ + 1);
                }
                float post = mag2 / std::max(noise_psd_[k], 1e-12f);
                if (k >= 2 && k <= 45) {
                    speechSnrSum += std::min(post, 25.0f);
                    speechFlux += std::max(0.0f, mag - prev_mag_[k]);
                } else if (k > 55) {
                    highFlux += std::max(0.0f, mag - prev_mag_[k]);
                }
            }
            if (!noise_init_) {
                init_frames_++;
                if (init_frames_ >= 8) noise_init_ = true;
            }

            // Minimum-statistics periodic anchor (~1.5s = 280 hops) prevents loud ambient noise from locking vad=1.0 forever!
            int anchorPeriod = (isNuclear || isFanHum) ? 180 : 280;
            if (min_track_frames_ >= anchorPeriod) {
                for (int k = 1; k < kBins; ++k) {
                    if (min_psd_[k] < 100.0f) {
                        noise_psd_[k] = 0.65f * noise_psd_[k] + 0.35f * (min_psd_[k] * 1.18f);
                    }
                    min_psd_[k] = 1e3f;
                }
                min_track_frames_ = 0;
            }

            float avgSpeechSnr = speechSnrSum / 44.0f;
            float vad = std::clamp((avgSpeechSnr - 1.3f) / 3.0f, 0.0f, 1.0f);
            float clickFluxRatio = isKeyKill ? 1.35f : isNuclear ? 1.45f : 1.8f;
            bool isClick = keyboard_killer && (highFlux > speechFlux * clickFluxRatio) && (vad < (isKeyKill ? 0.55f : 0.38f));
            if (isClick) vad *= isKeyKill ? 0.12f : 0.25f;
            vadAcc += vad;
            hops++;

            float gMin = std::max(minFloor, 1.0f - strength * (1.0f - minFloor));
            constexpr float alphaDd = 0.96f;

            for (int k = 0; k < kBins; ++k) {
                float mag2 = (re[k] * re[k] + im[k] * im[k]) * kPowerNorm + 1e-12f;
                float mag = std::sqrt(mag2);

                if (mag2 < noise_psd_[k]) {
                    noise_psd_[k] = 0.86f * noise_psd_[k] + 0.14f * mag2;
                } else if (vad < 0.22f) {
                    float adapt = (isNuclear || isFanHum) ? 0.035f : 0.015f;
                    noise_psd_[k] = (1.0f - adapt) * noise_psd_[k] + adapt * mag2;
                }

                float effNoise = std::max(noise_psd_[k] * overSub, 1e-12f);
                float postSnr = mag2 / effNoise;
                float priorSnr = alphaDd * (prev_gain_[k] * prev_gain_[k] * prev_post_snr_[k])
                               + (1.0f - alphaDd) * std::max(postSnr - 1.0f, 0.0f);

                float wiener = priorSnr / (1.0f + priorSnr);
                if (isNuclear) {
                    // Dual-pass Ephraim-Malah + aggressive power-law suppression
                    float pass2 = (wiener * wiener * postSnr) / (1.0f + wiener * wiener * postSnr);
                    wiener = 0.45f * wiener + 0.55f * pass2;
                } else if (isCryo) {
                    // Per-bin spectral gate: zero-floor below threshold with smooth cubic knee
                    float knee = std::clamp((postSnr - 1.35f) / 2.2f, 0.0f, 1.0f);
                    wiener *= knee * knee * (3.0f - 2.0f * knee);
                }

                float extraAtten = 1.0f;
                if (isClick && k > (isKeyKill ? 28 : 50)) {
                    extraAtten *= isKeyKill ? 0.06f : isNuclear ? 0.08f : 0.20f;
                }
                if (isIsolate) {
                    // Formant speech band emphasis: 110 Hz (bin 1) .. 4.3 kHz (bin 46); suppress out-of-band noise
                    if (k < 2) extraAtten *= 0.15f;
                    else if (k > 48) extraAtten *= (0.18f + 0.72f * vad);
                } else if (isFanHum && k <= 6) {
                    // Extra low-end fan rumble suppression (<560 Hz) during non-speech
                    extraAtten *= (0.25f + 0.75f * vad);
                }

                float g = std::clamp(wiener * extraAtten, gMin, 1.0f);
                targetG[k] = (1.0f - strength) + strength * g;

                prev_post_snr_[k] = postSnr;
                prev_gain_[k] = g;
                prev_mag_[k] = mag;
            }

            for (int k = 0; k < kBins; ++k) {
                float fSmooth = (k > 0 && k < kBins - 1)
                    ? (0.20f * targetG[k - 1] + 0.60f * targetG[k] + 0.20f * targetG[k + 1])
                    : targetG[k];
                float alphaT = (fSmooth > smooth_gain_[k]) ? (isCryo ? 0.80f : 0.65f) : (isNuclear || isCryo ? 0.42f : 0.28f);
                smooth_gain_[k] = smooth_gain_[k] * (1.0f - alphaT) + fSmooth * alphaT;

                float g = smooth_gain_[k];
                re[k] *= g;
                im[k] *= g;
                if (k > 0 && k < kBins - 1) {
                    re[kFft - k] *= g;
                    im[kFft - k] *= g;
                }
            }
            if (hpf_.load() || isFanHum || isNuclear) {
                re[0] = 0.0f;
                im[0] = 0.0f;
            }

            fft512(re, im, true);
            for (int n = 0; n < kFft; ++n) {
                out_ola_[n] += re[n];
            }
            out_fifo_.insert(out_fifo_.end(), out_ola_, out_ola_ + kHop);
            std::memmove(out_ola_, out_ola_ + kHop, sizeof(float) * kHop);
            std::memset(out_ola_ + kHop, 0, sizeof(float) * kHop);

            std::memmove(in_ring_, in_ring_ + kHop, sizeof(float) * kHop);
            ring_fill_ = kHop;
        }
    }

    if (hops > 0) vad_prob_.store(vadAcc / float(hops));

    if (int32_t(out_fifo_.size()) >= count) {
        std::memcpy(pcm, out_fifo_.data(), sizeof(float) * size_t(count));
        out_fifo_.erase(out_fifo_.begin(), out_fifo_.begin() + count);
    }
}

void NoiseSuppressor::processStudioDsp(float* pcm, int32_t count, int32_t mode) {
    float rms = calcRms(pcm, count);
    float rmsDb = 20.0f * std::log10(std::max(rms, 1e-6f));
    float gateThr = gate_db_.load();
    bool tightGate = (mode == FC_NOISE_CRYO_GATE || mode == FC_NOISE_NUCLEAR);
    int hangMax = (mode == FC_NOISE_CRYO_GATE) ? 10 : (mode == FC_NOISE_NUCLEAR) ? 16 : 25;

    bool open = (rmsDb > gateThr) || (vad_prob_.load() > (tightGate ? 0.55f : 0.45f) && rmsDb > gateThr - 6.0f);
    if (open) gate_hang_ = hangMax;
    else if (gate_hang_ > 0) gate_hang_--;

    voice_active_.store(gate_hang_ > 0);
    float targetGate = (gate_hang_ > 0) ? 1.0f : 0.0f;

    float targetAgc = agc_gain_;
    if (agc_.load() && gate_hang_ > 0 && rms > 0.006f) {
        agc_env_ = agc_env_ * 0.94f + rms * 0.06f;
        float desired = std::clamp(0.125f / std::max(agc_env_, 0.015f), 0.6f, 2.5f);
        targetAgc = agc_gain_ * 0.92f + desired * 0.08f;
    } else if (!agc_.load()) {
        targetAgc = 1.0f;
    }

    float atk = tightGate ? 0.025f : 0.012f;
    float rel = (mode == FC_NOISE_CRYO_GATE) ? 0.0045f : (mode == FC_NOISE_NUCLEAR) ? 0.0028f : 0.0015f;
    for (int i = 0; i < count; ++i) {
        gate_gain_ += (targetGate - gate_gain_) * (targetGate > gate_gain_ ? atk : rel);
        if (mode == FC_NOISE_CRYO_GATE && targetGate == 0.0f && gate_gain_ < 0.001f) gate_gain_ = 0.0f;
        agc_gain_ += (targetAgc - agc_gain_) * 0.001f;
        float s = pcm[i] * gate_gain_ * agc_gain_;
        if (!isFiniteFast(s)) s = 0.0f;
        else if (s > 0.94f) s = 0.94f + 0.05f * std::tanh((s - 0.94f) * 10.0f);
        else if (s < -0.94f) s = -0.94f + 0.05f * std::tanh((s + 0.94f) * 10.0f);
        pcm[i] = s;
    }
}

} // namespace fc
