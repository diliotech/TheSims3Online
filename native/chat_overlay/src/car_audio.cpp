#include "car_audio.h"
#include "logger.h"
#include <xaudio2.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <vector>

namespace {
constexpr uint32_t kAudioMagic = 0x31445541; // AUD1
constexpr uint32_t kSampleRate = 48000;
constexpr float kPi = 3.14159265358979323846f;
struct SharedCar {
    uint32_t active = 0, horn = 0, impact = 0;
    uint32_t radio = 0;
    float speed = 0, throttle = 0, gain = 0, pan = 0, impactStrength = 0;
};
struct VoiceSet {
    IXAudio2SourceVoice* idle = nullptr;
    IXAudio2SourceVoice* load = nullptr;
    IXAudio2SourceVoice* horn = nullptr;
    IXAudio2SourceVoice* impact = nullptr;
    IXAudio2SourceVoice* tire = nullptr;
    uint32_t lastHorn = 0, lastImpact = 0;
    float rpm = 900, idleVolume = 0, loadVolume = 0;
};
IXAudio2* g_engine = nullptr;
IXAudio2MasteringVoice* g_master = nullptr;
std::array<VoiceSet, 2> g_cars{};
std::vector<int16_t> g_idle, g_load, g_horn, g_impact, g_tire;
ULONGLONG g_lastUpdate = 0;

uint32_t ReadWord(const volatile unsigned char* p) {
    return *reinterpret_cast<const volatile uint32_t*>(p);
}
float FromBits(uint32_t bits) {
    float value;
    std::memcpy(&value, &bits, sizeof(value));
    return value;
}
bool ReadCar(const volatile unsigned char* base, int index, SharedCar& car) {
    if (!base || ReadWord(base) != kAudioMagic || ReadWord(base + 4) != 1) return false;
    const volatile unsigned char* p = base + 8 + index * 40;
    for (int attempt = 0; attempt < 2; ++attempt) {
        const uint32_t before = ReadWord(p);
        if (before & 1) continue;
        car.active = ReadWord(p + 4);
        car.speed = FromBits(ReadWord(p + 8));
        car.throttle = FromBits(ReadWord(p + 12));
        car.gain = FromBits(ReadWord(p + 16));
        car.horn = ReadWord(p + 20);
        car.pan = FromBits(ReadWord(p + 24));
        car.radio = ReadWord(p + 28);
        car.impact = ReadWord(p + 32);
        car.impactStrength = FromBits(ReadWord(p + 36));
        if (ReadWord(p) == before) return true;
    }
    return false;
}
std::vector<int16_t> EngineLoop(int pulses, bool loaded) {
    std::vector<int16_t> samples(kSampleRate);
    for (uint32_t i = 0; i < kSampleRate; ++i) {
        const float t = static_cast<float>(i) / kSampleRate;
        const float a = 2.f * kPi * pulses * t;
        const float harmonic = 0.55f * std::sin(a) + 0.25f * std::sin(2.f * a + 0.18f) +
            0.12f * std::sin(3.f * a + 0.4f) + 0.08f * std::sin(4.f * a);
        const float texture = 0.14f * std::sin(6.f * a + 0.3f) + 0.07f * std::sin(7.f * a + 0.3f) +
            0.04f * std::sin(11.f * a + 0.7f);
        const float pulse = 0.65f + 0.35f * std::cos(a);
        const float sound = (harmonic * pulse + (loaded ? texture * 2.f : texture)) *
            (loaded ? 0.52f : 0.56f);
        samples[i] = static_cast<int16_t>(std::clamp(sound, -1.f, 1.f) * 32767.f);
    }
    return samples;
}
std::vector<int16_t> HornClip() {
    constexpr uint32_t length = kSampleRate * 3 / 5;
    std::vector<int16_t> samples(length);
    for (uint32_t i = 0; i < length; ++i) {
        const float t = static_cast<float>(i) / kSampleRate;
        const float attack = std::min(1.f, t / 0.025f);
        const float release = std::min(1.f, (0.6f - t) / 0.12f);
        const float envelope = std::max(0.f, std::min(attack, release));
        const float sound = (0.48f * std::sin(2.f * kPi * 370.f * t) +
            0.35f * std::sin(2.f * kPi * 440.f * t) +
            0.12f * std::sin(2.f * kPi * 740.f * t)) * envelope;
        samples[i] = static_cast<int16_t>(std::clamp(sound, -1.f, 1.f) * 32767.f);
    }
    return samples;
}
std::vector<int16_t> TireLoop() {
    std::vector<int16_t> samples(kSampleRate);
    uint32_t noise = 1729;
    float previous = 0.f;
    for (uint32_t i = 0; i < kSampleRate; ++i) {
        noise = noise * 1664525U + 1013904223U;
        const float white = static_cast<float>(noise >> 16) / 32768.f - 1.f;
        const float t = static_cast<float>(i) / kSampleRate;
        const float rubber = std::sin(2.f * kPi * 830.f * t + 0.65f * std::sin(2.f * kPi * 29.f * t));
        samples[i] = static_cast<int16_t>(6500.f * (rubber * 0.61f + (white - previous) * 0.19f));
        previous = white;
    }
    return samples;
}
std::vector<int16_t> ImpactClip() {
    constexpr uint32_t length = kSampleRate * 2 / 5;
    std::vector<int16_t> samples(length);
    uint32_t noise = 0x47a2f19d;
    float rattle = 0.f;
    for (uint32_t i = 0; i < length; ++i) {
        const float t = static_cast<float>(i) / kSampleRate;
        noise = noise * 1664525u + 1013904223u;
        const float grain = static_cast<float>((noise >> 16) & 0xffff) / 32768.f - 1.f;
        rattle = rattle * 0.82f + grain * 0.18f;
        const float thud = std::sin(2.f * kPi * (92.f * t - 65.f * t * t)) * std::exp(-t * 21.f);
        const float metal = rattle * std::exp(-t * 16.f);
        const float sound = (thud * 0.58f + metal * 0.5f) * std::min(1.f, t / 0.003f);
        samples[i] = static_cast<int16_t>(std::clamp(sound, -1.f, 1.f) * 32767.f);
    }
    return samples;
}
IXAudio2SourceVoice* CreateVoice(const std::vector<int16_t>& samples, bool loop) {
    WAVEFORMATEX format{};
    format.wFormatTag = WAVE_FORMAT_PCM;
    format.nChannels = 1;
    format.nSamplesPerSec = kSampleRate;
    format.wBitsPerSample = 16;
    format.nBlockAlign = 2;
    format.nAvgBytesPerSec = kSampleRate * 2;
    IXAudio2SourceVoice* voice = nullptr;
    if (FAILED(g_engine->CreateSourceVoice(&voice, &format, 0, 4.f))) return nullptr;
    if (loop) {
        XAUDIO2_BUFFER buffer{};
        buffer.AudioBytes = static_cast<UINT32>(samples.size() * sizeof(int16_t));
        buffer.pAudioData = reinterpret_cast<const BYTE*>(samples.data());
        buffer.LoopCount = XAUDIO2_LOOP_INFINITE;
        if (FAILED(voice->SubmitSourceBuffer(&buffer)) || FAILED(voice->Start())) {
            voice->DestroyVoice();
            return nullptr;
        }
        voice->SetVolume(0.f);
    }
    return voice;
}
void SoundHorn(VoiceSet& car) {
    if (!car.horn) return;
    car.horn->Stop();
    car.horn->FlushSourceBuffers();
    XAUDIO2_BUFFER buffer{};
    buffer.Flags = XAUDIO2_END_OF_STREAM;
    buffer.AudioBytes = static_cast<UINT32>(g_horn.size() * sizeof(int16_t));
    buffer.pAudioData = reinterpret_cast<const BYTE*>(g_horn.data());
    if (SUCCEEDED(car.horn->SubmitSourceBuffer(&buffer))) car.horn->Start();
}
void SoundImpact(VoiceSet& car, float strength) {
    if (!car.impact) return;
    car.impact->Stop();
    car.impact->FlushSourceBuffers();
    XAUDIO2_BUFFER buffer{};
    buffer.Flags = XAUDIO2_END_OF_STREAM;
    buffer.AudioBytes = static_cast<UINT32>(g_impact.size() * sizeof(int16_t));
    buffer.pAudioData = reinterpret_cast<const BYTE*>(g_impact.data());
    car.impact->SetFrequencyRatio(0.8f + strength * 0.45f);
    if (SUCCEEDED(car.impact->SubmitSourceBuffer(&buffer))) car.impact->Start();
}
void DestroyVoice(IXAudio2SourceVoice*& voice) {
    if (voice) { voice->Stop(); voice->DestroyVoice(); voice = nullptr; }
}
} // namespace

namespace CarAudio {
void Initialize() {
    if (g_engine) return;
    g_idle = EngineLoop(30, false);
    g_load = EngineLoop(60, true);
    g_horn = HornClip();
    g_impact = ImpactClip();
    g_tire = TireLoop();
    if (FAILED(XAudio2Create(&g_engine, 0, XAUDIO2_DEFAULT_PROCESSOR)) ||
        FAILED(g_engine->CreateMasteringVoice(&g_master))) {
        Logger::Error("Car audio XAudio2 initialization failed.");
        Shutdown();
        return;
    }
    for (VoiceSet& car : g_cars) {
        car.idle = CreateVoice(g_idle, true);
        car.load = CreateVoice(g_load, true);
        car.horn = CreateVoice(g_horn, false);
        car.impact = CreateVoice(g_impact, false);
        car.tire = CreateVoice(g_tire, true);
        if (!car.idle || !car.load || !car.horn || !car.impact || !car.tire) {
            Logger::Error("Car audio source voice creation failed.");
            Shutdown();
            return;
        }
    }
    g_lastUpdate = GetTickCount64();
    Logger::Info("Car audio XAudio2 initialized.");
}
void Update(const volatile unsigned char* sharedState, bool foreground) {
    if (!g_engine) return;
    const ULONGLONG now = GetTickCount64();
    const float dt = std::clamp(static_cast<float>(now - g_lastUpdate) / 1000.f, 0.f, 0.1f);
    g_lastUpdate = now;
    for (int i = 0; i < 2; ++i) {
        VoiceSet& voice = g_cars[i];
        SharedCar state;
        if (!ReadCar(sharedState, i, state) || !state.active ||
            !std::isfinite(state.speed) || !std::isfinite(state.throttle) || !std::isfinite(state.gain) ||
            !std::isfinite(state.pan) || !std::isfinite(state.impactStrength))
            state = SharedCar{};
        const float speed = std::clamp(std::abs(state.speed), 0.f, 15.f);
        const float throttle = std::clamp(state.throttle, 0.f, 1.f);
        const float gain = foreground ? std::clamp(state.gain, 0.f, 1.f) : 0.f;
        const float gearSpeed = speed < 5.5f ? speed * 400.f :
            speed < 10.5f ? 1200.f + (speed - 5.5f) * 300.f : 1600.f + (speed - 10.5f) * 250.f;
        const float targetRpm = 900.f + gearSpeed + throttle * 520.f;
        voice.rpm += (targetRpm - voice.rpm) * std::min(1.f, dt * 5.f);
        const float loadBlend = state.active ? std::clamp(0.08f + throttle * 0.65f + speed / 15.f * 0.22f, 0.f, 0.9f) : 0.f;
        const float engineMix = state.radio & 1 ? 0.68f : 1.f;
        const float idleTarget = state.active ? gain * engineMix * 0.50f * (1.f - loadBlend) : 0.f;
        const float loadTarget = state.active ? gain * engineMix * 0.28f * loadBlend : 0.f;
        voice.idleVolume += (idleTarget - voice.idleVolume) * std::min(1.f, dt * 7.f);
        voice.loadVolume += (loadTarget - voice.loadVolume) * std::min(1.f, dt * 7.f);
        voice.idle->SetFrequencyRatio(std::clamp(voice.rpm / 900.f, 0.8f, 3.8f));
        voice.load->SetFrequencyRatio(std::clamp(voice.rpm / 1800.f, 0.5f, 2.5f));
        voice.idle->SetVolume(voice.idleVolume);
        voice.load->SetVolume(voice.loadVolume);
        voice.horn->SetVolume(gain * 0.46f);
        const float slip = static_cast<float>((state.radio >> 8) & 255) / 255.f;
        voice.tire->SetVolume(gain * engineMix * slip * 0.34f);
        voice.tire->SetFrequencyRatio(0.85f + 0.25f * slip);
        const float impactStrength = std::clamp(state.impactStrength, 0.f, 1.f);
        voice.impact->SetVolume(gain * (0.20f + impactStrength * 1.04f));
        XAUDIO2_VOICE_DETAILS output{};
        g_master->GetVoiceDetails(&output);
        if (output.InputChannels == 2) {
            const float pan = std::clamp(state.pan, -1.f, 1.f);
            const float matrix[2] = {std::sqrt((1.f - pan) * 0.5f), std::sqrt((1.f + pan) * 0.5f)};
            voice.idle->SetOutputMatrix(g_master, 1, 2, matrix);
            voice.load->SetOutputMatrix(g_master, 1, 2, matrix);
            voice.horn->SetOutputMatrix(g_master, 1, 2, matrix);
            voice.impact->SetOutputMatrix(g_master, 1, 2, matrix);
            voice.tire->SetOutputMatrix(g_master, 1, 2, matrix);
        }
        if (state.horn != voice.lastHorn) {
            voice.lastHorn = state.horn;
            if (state.active && foreground) SoundHorn(voice);
        }
        if (state.impact != voice.lastImpact) {
            voice.lastImpact = state.impact;
            if (state.active && foreground) SoundImpact(voice, impactStrength);
        }
    }
}
void Shutdown() {
    for (VoiceSet& car : g_cars) {
        DestroyVoice(car.idle);
        DestroyVoice(car.load);
        DestroyVoice(car.horn);
        DestroyVoice(car.impact);
        DestroyVoice(car.tire);
        car = VoiceSet{};
    }
    if (g_master) { g_master->DestroyVoice(); g_master = nullptr; }
    if (g_engine) { g_engine->Release(); g_engine = nullptr; }
    g_idle.clear(); g_load.clear(); g_horn.clear(); g_impact.clear(); g_tire.clear();
}
} // namespace CarAudio
