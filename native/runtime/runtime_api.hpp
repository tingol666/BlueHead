/* Native ABI references outlive all USB/audio workers. Apache-2.0. */
#pragma once
#include "runtime_common.hpp"
extern "C" {
#include "audio_device.h"
#include "media_engine.h"
#include "voice_engine.h"
#include "audio_format_plan.h"
}
namespace bh {
// clang-format off
#define AUDIO_APIS(X) \
  X(bh_media_log_quiet, void, ()) \
  X(bh_mix_create, void *, ()) \
  X(bh_mix_free, void, (void *)) \
  X( bh_mix_add, int, (void *, uint32_t, uint32_t)) \
  X(bh_mix_remove, void, (void *, int)) \
  X(bh_mix_clear, void, (void *, int)) \
  X(bh_mix_format, int, (void *, int, uint32_t)) \
  X(bh_mix_format_prepare, BhMixFormatPlan *, (void *, int, uint32_t, uint32_t, int *)) \
  X(bh_mix_format_try_commit, int, (BhMixFormatPlan *)) \
  X(bh_mix_format_plan_free, void, (BhMixFormatPlan *)) \
  X(bh_mix_gain, void, (void *, int, float)) \
  X(bh_mix_connected, void, (void *, int, int)) \
  X( bh_mix_gate, void, (void *, int, int)) \
  X(bh_mix_call, void, (void *, int)) \
  X(bh_mix_master, void, (void *, float)) \
  X(bh_mix_clock_config, int, (void *, float, float)) \
  X( bh_mix_render, int, (void *, float *, uint32_t, float)) \
  X(bh_mix_write, void, (void *, int, const float *, uint32_t)) \
  X(bh_mix_write_fenced, void, (void *, int, const float *, const uint8_t *, uint32_t)) \
  X( bh_mix_write_s16_mono, void, (void *, int, const int16_t *, uint32_t)) \
  X(bh_mix_write_f32_mono, void, (void *, int, const float *, uint32_t)) \
  X(bh_mix_write_f32_mono_fenced, void, (void *, int, const float *, const uint8_t *, uint32_t)) \
  X(bh_mix_timeline, int, (void *, int, int)) \
  X(bh_mix_budget, int, (void *, int, uint32_t)) \
  X(bh_mix_observe, void, (void *, int, uint64_t, uint64_t)) \
  X(bh_mix_observe_confident, void, (void *, int, uint64_t, uint64_t, uint32_t)) \
  X(bh_mix_gap_budget, void, (void *, int, uint32_t, uint64_t, uint32_t *, uint32_t *)) \
  X(bh_mix_playout_frames, uint32_t, (void *, int, uint64_t *)) \
  X(bh_mix_value, uint64_t, (void *, int, int)) \
  X(bh_media_create, BhMedia *, (int, int, int, int)) \
  X( bh_media_destroy, void, (BhMedia *)) \
  X(bh_media_restart, int, (BhMedia *)) \
  X(bh_media_recover_decoder, int, (BhMedia *)) \
  X(bh_media_feed, int, (BhMedia *, const uint8_t *, uint32_t)) \
  X(bh_media_gap_context, void, (BhMedia *, uint32_t, uint32_t)) \
  X(bh_media_drain_confidence, uint32_t, (BhMedia *)) \
  X(bh_media_drain_mixer, uint32_t, (BhMedia *, void *, int)) \
  X(bh_media_drain_mixer_at, uint32_t, (BhMedia *, void *, int, uint64_t)) \
  X(bh_media_discard, void, (BhMedia *)) \
  X(bh_media_value, uint64_t, (BhMedia *, int)) \
  X( bh_up_create, void *, ()) \
  X(bh_up_free, void, (void *)) \
  X(bh_up_clear, void, (void *, int)) \
  X( bh_up_rate, int, (void *, uint32_t)) \
  X(bh_up_adaptive, int, (void *, int)) \
  X(bh_up_output_rate, int, (void *, uint32_t)) \
  X(bh_up_source_rate, int, (void *, int, uint32_t)) \
  X(bh_up_source_prepare, BhUpSourcePlan *, (void *, int, uint32_t, uint32_t, int *)) \
  X(bh_up_source_try_commit, int, (BhUpSourcePlan *)) \
  X(bh_up_source_plan_free, void, (BhUpSourcePlan *)) \
  X( bh_up_gain, void, (void *, float, float, float, int)) \
  X(bh_up_write, void, (void *, int, const uint8_t *, uint32_t)) \
  X(bh_up_read, int, (void *, uint8_t *, uint32_t)) \
  X(bh_up_write_f32, int, (void *, int, const float *, uint32_t)) \
  X(bh_up_read_f32, int, (void *, float *, uint32_t)) \
  X(bh_up_budget, int, (void *, uint32_t, int)) \
  X(bh_up_observe, void, (void *, int, uint64_t, uint64_t)) \
  X(bh_up_value, uint64_t, (void *, int, int)) \
  X(bh_capture_create, void *, (uint32_t, uint32_t, uint32_t)) \
  X(bh_capture_free, void, (void *)) \
  X(bh_capture_push, int, (void *, const float *, uint32_t)) \
  X(bh_capture_read, int, (void *, int16_t *, uint32_t)) \
  X(bh_capture_read_f32, int, (void *, float *, uint32_t)) \
  X(bh_capture_reset, void, (void *)) \
  X(bh_capture_clock, int, (void *, uint64_t *, uint64_t *)) \
  X(bh_mix_master_value, float, (void *))
#define DEVICE_APIS(X) \
  X(bh_device_endpoint,int,(BhAudioDevice*,wchar_t*,uint32_t)) \
  X(bh_device_error_category,int,(int)) \
  X(bh_device_timing,uint64_t,(BhAudioDevice*,int)) \
  X(bh_device_offline_process,int,(BhAudioDevice*,const float*,float*,uint32_t)) \
  X(bh_device_offline,BhAudioDevice*,(BhDeviceContext*,uint32_t,void*,uint32_t,uint32_t,uint32_t,int*)) \
  X(bh_device_context_create, BhDeviceContext *, (const wchar_t *, int *)) \
  X(bh_device_context_close, int, (BhDeviceContext *)) \
  X(bh_device_inventory, int, (BhDeviceContext *, BhEndpoint *, uint32_t, uint32_t *)) \
  X(bh_device_open_output, BhAudioDevice *, (BhDeviceContext *, void *, const wchar_t *, int *)) \
  X(bh_device_open_capture, BhAudioDevice *, (BhDeviceContext *, const wchar_t *, uint32_t, int *)) \
  X(bh_device_start, int, (BhAudioDevice *)) \
  X(bh_device_stop, int, (BhAudioDevice *)) \
  X(bh_device_close, int, (BhAudioDevice *)) \
  X(bh_device_active, int, (BhAudioDevice *)) \
  X( bh_device_stats, int, (BhAudioDevice *, BhDeviceStats *)) \
  X(bh_device_read, int, (BhAudioDevice *, int16_t *, uint32_t)) \
  X(bh_device_read_f32, int, (BhAudioDevice *, float *, uint32_t)) \
  X(bh_device_capture_block, void, (BhAudioDevice *, int)) \
  X(bh_device_clock, int, (BhAudioDevice *, uint64_t *, uint64_t *)) \
  X(bh_device_ready_event, void, (BhAudioDevice *, void *))
#define VOICE_APIS(X) \
  X(bh_voice_reset_rx, int, (bh_voice *)) \
  X(bh_voice_skip_rx, int, (bh_voice *, uint32_t)) \
  X(bh_voice_reanchor_rx_clock, int, (bh_voice *)) \
  X(bh_voice_rx_clock_known, uint32_t, (const bh_voice *)) \
  X(bh_voice_create, bh_voice *, (uint32_t)) \
  X(bh_voice_create_at, bh_voice *, (uint32_t, uint32_t)) \
  X(bh_voice_pcm_rate, uint32_t, (const bh_voice *)) \
  X(bh_voice_destroy, void, (bh_voice *)) \
  X( bh_voice_encode, int, (bh_voice *, const int16_t *, uint32_t, uint8_t *, uint32_t)) \
  X(bh_voice_encode_f32, int, (bh_voice *, const float *, uint32_t, uint8_t *, uint32_t)) \
  X(bh_voice_clear_tx_history, int, (bh_voice *)) \
  X(bh_voice_push_rx, int, (bh_voice *, const uint8_t *, uint32_t, uint32_t)) \
  X(bh_voice_read_pcm, uint32_t, (bh_voice *, int16_t *, uint32_t)) \
  X(bh_voice_read_f32, uint32_t, (bh_voice *, float *, uint32_t)) \
  X(bh_voice_read_f32_fenced, uint32_t, (bh_voice *, float *, uint8_t *, uint32_t)) \
  X(bh_voice_drain_confidence, uint32_t, (const bh_voice *)) \
  X(bh_voice_conceal, int, (bh_voice *, uint32_t)) \
  X(bh_voice_get_stats, int, (const bh_voice *, bh_voice_stats *, uint32_t))
#define LOOP_APIS(X) \
  X(bh_loop_open_endpoint, void *, (const wchar_t *, DWORD *)) \
  X(bh_loop_open, void *, (DWORD, DWORD *)) \
  X(bh_loop_read, int, (void *, float *, UINT)) \
  X(bh_loop_capture_block, void, (void *, int)) \
  X(bh_loop_error, DWORD, (void *)) \
  X(bh_loop_clock, int, (void *, uint64_t *, uint64_t *)) \
  X(bh_loop_close, int, (void *)) \
  X(bh_loop_ready_event, void, (void *, void *))
#define CONTINUITY_APIS(X) \
  X(bh_mix_continuity,int,(void*,int,int,uint32_t,uint32_t)) \
  X(bh_up_continuity,int,(void*,int)) \
  X(bh_media_continuity,int,(BhMedia*,int))
// clang-format on
struct Api {
  Module audio, device, voice, loop;
#define DECLARE(name, ret, args)                                                                   \
  using name##_type = ret(*) args;                                                                 \
  name##_type name = nullptr;
  AUDIO_APIS(DECLARE)
  CONTINUITY_APIS(DECLARE)
  DEVICE_APIS(DECLARE)
  VOICE_APIS(DECLARE)
  LOOP_APIS(DECLARE)
#undef DECLARE
  explicit Api(const fs::path &p)
      : audio(p / L"bluehead_audio.dll"), device(p / L"bluehead_device.dll"),
        voice(p / L"bluehead_voice.dll"), loop(p / L"bluehead_loopback.dll") {
#define LOAD(name, ret, args) name = audio.get<name##_type>(#name);
    AUDIO_APIS(LOAD)
    CONTINUITY_APIS(LOAD)
#undef LOAD
#define LOAD(name, ret, args) name = device.get<name##_type>(#name);
    DEVICE_APIS(LOAD)
#undef LOAD
#define LOAD(name, ret, args) name = voice.get<name##_type>(#name);
    VOICE_APIS(LOAD)
#undef LOAD
#define LOAD(name, ret, args) name = loop.get<name##_type>(#name);
    LOOP_APIS(LOAD)
#undef LOAD
  }
};
} // namespace bh
