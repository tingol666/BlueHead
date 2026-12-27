using System.Text.Json;

namespace BlueHead.Desktop;

// This is the publication boundary, independent of the live telemetry schema.
// Never include arbitrary field names (some maps use addresses as keys), text,
// identifiers, raw controller handles, or the values of a new field by default.
internal static class DiagnosticCounters
{
    private static readonly HashSet<string> Groups = new(StringComparer.Ordinal)
    {
        "continuity", "devices", "recovery", "microphone", "output", "system", "system_source",
        "quality", "gains", "sources", "streams", "uplink", "voice", "le_source", "media", "usb"
    };
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "native_mixer", "native_runtime", "media_buffer_ms", "call_buffer_ms", "underruns", "rebuffer_events",
        "bridge_errors", "device_reopens", "diagnostic_errors", "active", "attempts", "automatic", "category_id",
        "failures", "native_code", "recoveries", "retry_in_ms", "feedback_blocked", "system_feedback_blocked",
        "effective_playback", "playback", "microphone", "microphone_active", "microphone_muted", "microphone_frames",
        "output_active", "system", "system_active", "system_frames", "peer_gain", "playable_frames", "playout_ready",
        "pcm_rate", "prefill_frames", "presented_frames", "queued_frames", "queued_ms", "buffer_ms", "written_frames",
        "accelerated_frames", "adaptive_target_ms", "expanded_frames", "invalid_samples", "merged_frames", "expired_frames",
        "fence_reanchors", "recovery_discarded_frames", "jitter_ms", "drift_ppm", "limited_frames", "limiter_lookahead_ms",
        "deadline_due_frames", "deadline_fenced_frames", "deadline_reserved_frames",
        "uplink_limited_frames", "uplink_limiter_lookahead_ms", "callback_period_searches", "gap_source_rate", "gap_owner",
        "gap_estimated_source_frames", "gap_exact_source_frames", "gap_omitted_exact_source_frames", "gap_omitted_unknown_units",
        "codec", "rate", "coded_bytes", "bitrate", "playing", "protected", "packets", "packets_per_second", "lost_packets",
        "dropped_packets", "dropped_frames", "malformed_packets", "last_packet_age_ms", "expired_packets", "decoded_frames",
        "decode_errors", "decoder_restarts", "timeline_resets", "concealed_frames", "concealed_silent_frames", "plc_frames",
        "clock_age_ms", "clock_locked", "clock_ppm", "clock_reanchors", "clock_rejected", "clock_samples", "producer_position_frames",
        "rx_bytes", "rx_packets", "rx_resets", "tx_packets", "tx_bytes", "tx_queued_frames", "tx_expired_bytes", "tx_expired_frames",
        "tx_last_encoded_age_ms", "tx_max_expired_age_ms", "tx_retired_frames", "tx_retired_bytes", "sent_coded_bytes", "duration_us",
        "blocks", "octets", "errors", "frames", "failed", "prepared", "dropped", "expired", "resets"
    };
    internal static Dictionary<string, object> Export(JsonElement node)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (node.ValueKind != JsonValueKind.Object) return result;
        foreach (var field in node.EnumerateObject())
        {
            var item = field.Value;
            if (item.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number)
            {
                if (Fields.Contains(field.Name)) result[field.Name] = item.Clone();
            }
            else if (Groups.Contains(field.Name))
            {
                if (item.ValueKind == JsonValueKind.Object)
                    result[field.Name] = Export(item);
                else if (item.ValueKind == JsonValueKind.Array)
                    result[field.Name] = item.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(Export).ToArray();
            }
        }
        return result;
    }
}
