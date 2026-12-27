"""LE presentation budget, including endpoint buffering and the existing SRC.

Control-plane calculations only. Like mature BAP renderers, the requested delay
is shared by the decoder queue and downstream endpoint; it is not added ON TOP
of the application's ordinary media buffering. No new SRC or signal processing.
"""

from dataclasses import dataclass
import math
from bumble.profiles.ascs import AseReasonCode as Reason
from .configuration import ConfigurationError


@dataclass(frozen=True)
class Plan:
    presentation_us: int
    queue_us: int
    endpoint_us: int
    minimum_us: int


@dataclass(frozen=True)
class Endpoint:
    period: int
    capacity: int
    rate: int
    lookahead: int

    @property
    def conservative(self):
        return math.ceil(self.capacity + self.period / 2 + self.lookahead)


def filter_support_us(input_rate, output_rate):
    """Future half of the existing polyphase kernel in audio_resample.h."""
    wing = 128 if output_rate <= 32000 and input_rate > output_rate else 80
    frames = math.ceil(wing * max(1, input_rate / output_rate))
    return math.ceil(frames * 1_000_000 / input_rate)


class PresentationBudget:
    def __init__(self, client):
        self.client = client

    def _endpoint(self, source):
        status = self.client.request("snapshot")
        devices = status.get("devices", {}) if isinstance(status, dict) else None
        if not isinstance(devices, dict):
            raise ConfigurationError("Invalid endpoint snapshot", Reason.PRESENTATION_DELAY, unsupported=True)
        endpoint = devices.get("microphone", devices.get("input", {})) if source else devices.get("output", {})
        if not isinstance(endpoint, dict):
            raise ConfigurationError("Invalid audio endpoint", Reason.PRESENTATION_DELAY, unsupported=True)
        period = endpoint.get("period_us", 10000)
        buffered = endpoint.get("buffer_us", 20000)
        for value in (period, buffered):
            if type(value) not in (int, float) or not 0 <= value <= 1000000:
                raise ConfigurationError(
                    "Invalid native endpoint timing", Reason.PRESENTATION_DELAY, unsupported=True
                )
        # Closed/unopened endpoints report zero timing; do not advertise an
        # unrealistically short delay before capture/playback has been opened.
        period = period or 10000
        buffered = buffered or 2 * period
        rate = 0 if source else endpoint.get("output_rate", 0)
        if type(rate) in (int, float) and rate == 0:
            rate = endpoint.get("sample_rate", 48000)
        if type(rate) not in (int, float) or (rate != 0 and not 8000 <= rate <= 384000) or rate != int(rate):
            raise ConfigurationError("Invalid endpoint rate", Reason.PRESENTATION_DELAY, unsupported=True)
        rate = rate or 48000
        frames = endpoint.get("filter_latency_frames", 0)
        if type(frames) not in (int, float) or not 0 <= frames <= rate:
            raise ConfigurationError("Invalid audio filter timing", Reason.PRESENTATION_DELAY, unsupported=True)
        return Endpoint(
            math.ceil(period), math.ceil(buffered), int(rate), max(1500, math.ceil(frames * 1000000 / rate))
        )

    def downstream(self, source=False):
        return self._endpoint(source).conservative

    def _limits(self, source, codec):
        device = self._endpoint(source)
        period = device.period
        interval = codec.interval_us
        if source:
            # Input is drained each period. The capture ring is capacity, not
            # an additional full render queue. Account for the phase of both
            # clocks, the limiter, a 1 ms handoff and any excess buffering.
            write, read = period, interval
            support = max(filter_support_us(rate, codec.rate) for rate in (device.rate, 48000))
            endpoint_floor = (period + interval + 1) // 2 + device.lookahead + 1000
            endpoint_floor += max(0, device.capacity - 2 * period)
        else:
            # The output callback is filling one of the reported periods.
            # Never reclaim time belonging to already queued output.
            write, read = interval, period
            support = filter_support_us(codec.rate, device.rate)
            endpoint_floor = max(period, device.capacity - period) + (period + 1) // 2 + device.lookahead
        # Audio Core centres its clock on queue + half a read. Fixed LE
        # schedules cannot grow the target when jitter arrives. Keep space
        # for FIR support and a delivery, including a bounded drift margin.
        required = support + (read + 1) // 2 + max(write, (write + 1) // 2 + 7000)
        required = max(interval, required)
        # Native budgets are in whole 48 kHz frames. Round up at this boundary.
        frames = (required * 48 + 999) // 1000
        queue = (frames * 1000 + 47) // 48
        minimum = max(device.conservative + interval, endpoint_floor + queue)
        return minimum, queue, device.conservative

    def capabilities(self, source, codec):
        minimum = ((self._limits(source, codec)[0] + 999) // 1000) * 1000
        if minimum > 80000:
            raise ConfigurationError(
                "Audio endpoint cannot meet LE presentation delay", Reason.PRESENTATION_DELAY, unsupported=True
            )
        return minimum, 80000, max(minimum, 40000), max(minimum, 60000)

    def plan(self, codec, presentation_us, *, source=False, broadcast=False):
        minimum, reserve, downstream = self._limits(source, codec)
        maximum = 180000 if broadcast else 80000
        if type(presentation_us) is not int or not minimum <= presentation_us <= maximum:
            raise ConfigurationError(
                "Requested presentation delay does not fit this audio endpoint",
                Reason.PRESENTATION_DELAY,
                unsupported=True,
            )
        queue = max(reserve, presentation_us - downstream)
        return Plan(presentation_us, queue, presentation_us - queue, minimum)
