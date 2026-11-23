"""Unit tests for the live_feedback package."""

from __future__ import annotations

import io
import json
import math
import socket
import struct
import sys
import time
from typing import Any, Dict, List, Optional, Tuple
from unittest.mock import patch
import urllib.error
import urllib.request

import brotli  # type: ignore[import-untyped]
import numpy as np
import pygame
import pytest

from live_feedback import evaluate_session
from live_feedback.audio import (
    AudioCuePlayer,
    loss_to_frequency_hz,
    synthesize_chirp_pcm,
    synthesize_tone_pcm,
)
from live_feedback.engine import (
    BenchmarkStore,
    LiveFeedbackEngine,
    TurnBenchmark,
    estimate_straight_delta_s,
    project_to_centerline,
)
from live_feedback.main import LiveFeedbackApp, LiveFeedbackController
from live_feedback.overlay import OverlayStateHub, build_best_turns_speed_grid
from live_feedback.stream_server import DecodedSample, LiveStreamServer
from live_feedback.track_loader import (
    TrackData,
    TrackLoader,
    parse_track_payload,
    resolve_track_origin,
)
from race_tools import assetto_corsa, rfactor


def _dominant_freq_hz(pcm: np.ndarray, sample_rate: int = 44100) -> float:
    arr = pcm.astype(np.float64)
    spec = np.abs(np.fft.rfft(arr))
    freqs = np.fft.rfftfreq(arr.size, d=1.0 / float(sample_rate))
    return float(freqs[int(np.argmax(spec))])


def _make_circle_track_payload(
    origin: rfactor.RFactorTrackOrigin,
    lap_length: float = 1000.0,
    num_pts: int = 200,
) -> Dict[str, Any]:
    radius = lap_length / (2.0 * math.pi)
    cl = []
    for i in range(num_pts):
        dist = (float(i) / float(num_pts)) * lap_length
        theta = (dist / lap_length) * (2.0 * math.pi)
        x = radius * math.cos(theta)
        z = radius * math.sin(theta)
        lat, lon = origin.to_gps(x, z)
        cl.append({'lat': lat, 'lon': lon, 'dist': dist})

    return {
        'track_name': 'Rowrah',
        'lap_length': lap_length,
        'center_line': cl,
        'turns': [
            {'name': 'Turn 1', 'start': 100.0, 'apex': 150.0, 'end': 200.0},
            {'name': 'Turn 2', 'start': 450.0, 'apex': 500.0, 'end': 550.0},
        ],
    }


def _circle_xy_at_dist(dist: float, lap_length: float = 1000.0) -> Tuple[float, float]:
    radius = lap_length / (2.0 * math.pi)
    theta = (dist / lap_length) * (2.0 * math.pi)
    return radius * math.cos(theta), radius * math.sin(theta)


def _frame_brt1_chunk(chunk_type: int, payload: bytes) -> bytes:
    return struct.pack('<HB', len(payload), chunk_type) + payload


def _encode_brt1_metadata(metadata: Dict[str, Any], channels: List[Dict[str, Any]]) -> bytes:
    body = json.dumps({'metadata': metadata, 'channels': channels}).encode('utf-8')
    return _frame_brt1_chunk(0x02, body)


def _encode_brt1_baseline(values: List[float]) -> bytes:
    payload = struct.pack(f'<{len(values)}d', *values)
    return _frame_brt1_chunk(0x03, payload)


def _encode_brt1_delta_rows(
    prev_values: List[float],
    rows: List[List[float]],
    scales: List[float],
) -> bytes:
    deltas: List[int] = []
    tracked = list(prev_values)
    for row in rows:
        for c, val in enumerate(row):
            if math.isnan(val):
                deltas.append(-32768)
                tracked[c] = float('nan')
            else:
                q = int(round((val - tracked[c]) / scales[c]))
                deltas.append(q)
                tracked[c] += q * scales[c]
    payload = struct.pack(f'<{len(deltas)}h', *deltas)
    return _frame_brt1_chunk(0x04, payload)


def _http_chunk(data: bytes) -> bytes:
    return f'{len(data):x}\r\n'.encode('ascii') + data + b'\r\n'


def test_loss_to_frequency_logarithmic_and_synthesis() -> None:
    f_0 = loss_to_frequency_hz(0.0)
    f_neg = loss_to_frequency_hz(-0.2)
    f_mid = loss_to_frequency_hz(0.25)
    f_max = loss_to_frequency_hz(0.50)
    f_over = loss_to_frequency_hz(1.50)

    assert math.isclose(f_0, 1200.0, rel_tol=1e-9)
    assert math.isclose(f_neg, 1200.0, rel_tol=1e-9)
    assert math.isclose(f_max, 240.0, rel_tol=1e-9)
    assert math.isclose(f_over, 240.0, rel_tol=1e-9)
    assert math.isclose(f_mid, math.sqrt(1200.0 * 240.0), rel_tol=1e-6)

    # Equal seconds-lost intervals must produce equal frequency ratios
    freqs = [loss_to_frequency_hz(0.1 * k) for k in range(6)]
    ratios = [freqs[k + 1] / freqs[k] for k in range(5)]
    for r in ratios:
        assert math.isclose(r, ratios[0], rel_tol=1e-7)

    tone = synthesize_tone_pcm(440.0, duration_s=0.16, volume=0.8, sample_rate=44100)
    assert tone.dtype == np.int16
    assert tone.size == int(round(0.16 * 44100))
    assert abs(int(tone[0])) < 50
    assert abs(int(tone[-1])) < 50
    assert abs(_dominant_freq_hz(tone, 44100) - 440.0) < 15.0

    chirp = synthesize_chirp_pcm(volume=0.8, sample_rate=44100)
    assert chirp.dtype == np.int16
    first_half = chirp[:int(0.065 * 44100)]
    second_half = chirp[-int(0.095 * 44100):]
    assert _dominant_freq_hz(second_half, 44100) > _dominant_freq_hz(first_half, 44100)


def test_audio_cue_player_pygame_playback(monkeypatch: pytest.MonkeyPatch) -> None:
    player = AudioCuePlayer(volume=0.05)
    try:
        try:
            player.init_mixer()
        except pygame.error:
            monkeypatch.setenv('SDL_AUDIODRIVER', 'dummy')
            player.init_mixer()

        player.play_tone_hz(880.0)
        assert player._active_sound is not None
        player.play_new_best()
        assert player._active_sound is not None
    finally:
        player.stop()


def test_audio_cue_player_dispatch_and_mute() -> None:
    player = AudioCuePlayer(volume=0.75, muted=False)
    played: List[Tuple[str, Optional[float]]] = []

    with patch.object(player, 'play_new_best', side_effect=lambda: played.append(('chirp', None))), \
         patch.object(player, 'play_tone_hz', side_effect=lambda hz: played.append(('tone', hz))):
        player.play_turn_cue(-0.025)
        player.play_turn_cue(0.00)
        player.play_turn_cue(0.25)
        player.set_muted(True)
        player.play_turn_cue(0.10)

    assert len(played) == 3
    assert played[0][0] == 'chirp'
    assert played[1][0] == 'tone' and math.isclose(played[1][1] or 0.0, 1200.0, rel_tol=1e-6)
    assert played[2][0] == 'tone' and math.isclose(
        played[2][1] or 0.0, math.sqrt(1200.0 * 240.0), rel_tol=1e-6
    )


def test_parse_track_payload_wraparound_and_chicane() -> None:
    origin = rfactor.get_track_origin('Rowrah')
    payload = _make_circle_track_payload(origin, lap_length=1000.0)
    payload['turns'] = [
        {'name': 'T1', 'start': 100.0, 'end': 180.0},
        {'name': 'T2 Chicane A', 'start': 260.0, 'end': 320.0},
        {'name': 'T3 Chicane B', 'start': 315.0, 'end': 380.0},
        {'name': 'T4 Final', 'start': 820.0, 'end': 900.0},
    ]

    track = parse_track_payload(payload)
    assert math.isclose(track.lap_length, 1000.0)
    assert len(track.turns) == 4
    # T1 straight goes 180 -> 260
    assert math.isclose(track.turns[0].straight_length, 80.0)
    # T2 overlaps T3 (315 <= 320), so straight is collapsed to 0
    assert math.isclose(track.turns[1].straight_length, 0.0)
    assert math.isclose(track.turns[1].straight_end, 320.0)
    # T4 wraps across S/F (900 -> 100 = 200 m)
    assert math.isclose(track.turns[3].straight_length, 200.0)
    assert math.isclose(track.turns[3].straight_end, 100.0)


def test_project_to_centerline_bounds_wrap_and_crossover() -> None:
    origin = rfactor.get_track_origin('Rowrah')
    track = parse_track_payload(_make_circle_track_payload(origin, lap_length=1000.0))

    # Out-of-bounds / invalid points
    assert project_to_centerline(0.0, 0.0, track) is None
    assert project_to_centerline(83.5, 73.0, track) is None
    assert project_to_centerline(float('nan'), 0.0, track) is None

    # Interpolated point near S/F wrap (998.5 m)
    x, z = _circle_xy_at_dist(998.5, lap_length=1000.0)
    lat, lon = origin.to_gps(x, z)
    proj = project_to_centerline(lat, lon, track, prev_dist=995.0)
    assert proj is not None
    assert abs(((proj - 998.5 + 500.0) % 1000.0) - 500.0) < 0.6

    # Crossover continuity bias: two centerline sections cross near (54.5515, -3.4390)
    base_lat = 54.5515
    base_lon = -3.4390
    n = 100
    cl_pts = []
    for i in range(n):
        dist = float(i) * 10.0
        if i < 50:
            # First pass goes North through crossing at idx=20 (dist=200)
            p_lat = base_lat + (i - 20) * 0.0001
            p_lon = base_lon
        else:
            # Second pass goes East through exact same point at idx=70 (dist=700)
            p_lat = base_lat
            p_lon = base_lon + (i - 70) * 0.00015
        cl_pts.append({'lat': p_lat, 'lon': p_lon, 'dist': dist})

    cross_track = parse_track_payload(
        {'track_name': 'Cross', 'lap_length': 1000.0, 'center_line': cl_pts, 'turns': []}
    )
    d_pass1 = project_to_centerline(base_lat, base_lon, cross_track, prev_dist=192.0)
    d_pass2 = project_to_centerline(base_lat, base_lon, cross_track, prev_dist=692.0)
    assert d_pass1 is not None and abs(d_pass1 - 200.0) < 2.0
    assert d_pass2 is not None and abs(d_pass2 - 700.0) < 2.0


def test_resolve_track_origin_leagues_and_metadata() -> None:
    rf_orig = resolve_track_origin('kartsim', 'Rowrah Lakeland Circuit 2026', 'Rowrah', {})
    assert isinstance(rf_orig, rfactor.RFactorTrackOrigin)

    ac_orig = resolve_track_origin('acevo', 'monza', 'monza', {})
    assert isinstance(ac_orig, assetto_corsa.AssettoCorsaTrackOrigin)

    custom_rf = resolve_track_origin(
        'kartsim',
        'CustomTrack',
        'CustomTrack',
        {'Track Origin Latitude': '52.1', 'Track Origin Longitude': '-1.2'},
    )
    assert isinstance(custom_rf, rfactor.RFactorTrackOrigin)
    assert math.isclose(custom_rf.lat, 52.1) and math.isclose(custom_rf.lon, -1.2)


def test_estimate_straight_delta_physics_and_braking_trim() -> None:
    accel = 2.0
    v0_ref = 16.0
    v0_curr = 14.5
    length_m = 200.0

    s_acc = np.linspace(0.0, length_m, 101)
    v_acc = np.sqrt(v0_ref ** 2 + 2.0 * accel * s_acc)

    # Exact analytical time difference on constant-acceleration straight
    t_ref = (math.sqrt(v0_ref ** 2 + 2.0 * accel * length_m) - v0_ref) / accel
    t_curr = (math.sqrt(v0_curr ** 2 + 2.0 * accel * length_m) - v0_curr) / accel
    expected_delta = t_curr - t_ref

    ref_clean = TurnBenchmark(
        turn_index=0,
        turn_name='T1',
        lap_num=1,
        corner_time_s=5.0,
        straight_time_s=t_ref,
        total_time_s=5.0 + t_ref,
        exit_speed_ms=v0_ref,
        straight_dists_m=s_acc,
        straight_speeds_ms=v_acc,
    )
    est_clean = estimate_straight_delta_s(v0_curr, ref_clean, max_session_speed_ms=40.0)
    assert abs(est_clean - expected_delta) < 0.002

    # Append 30 m of heavy braking (-6.0 m/s^2) at end of straight; should be trimmed cleanly
    s_brk = np.array([210.0, 220.0, 230.0])
    v_peak = float(v_acc[-1])
    v_brk = np.sqrt(np.maximum(4.0, v_peak ** 2 - 2.0 * 6.0 * (s_brk - 200.0)))
    ref_with_brake = TurnBenchmark(
        turn_index=0,
        turn_name='T1',
        lap_num=1,
        corner_time_s=5.0,
        straight_time_s=t_ref + 1.2,
        total_time_s=6.2 + t_ref,
        exit_speed_ms=v0_ref,
        straight_dists_m=np.concatenate([s_acc, s_brk]),
        straight_speeds_ms=np.concatenate([v_acc, v_brk]),
    )
    est_trimmed = estimate_straight_delta_s(v0_curr, ref_with_brake, max_session_speed_ms=40.0)
    assert abs(est_trimmed - expected_delta) < 0.003

    # Uphill slight deceleration (-0.8 m/s^2) must NOT be trimmed
    s_up = np.linspace(0.0, 100.0, 21)
    v_up = np.sqrt(20.0 ** 2 - 2.0 * 0.8 * s_up)
    ref_up = TurnBenchmark(
        turn_index=0,
        turn_name='Uphill',
        lap_num=1,
        corner_time_s=4.0,
        straight_time_s=5.2,
        total_time_s=9.2,
        exit_speed_ms=20.0,
        straight_dists_m=s_up,
        straight_speeds_ms=v_up,
    )
    est_up = estimate_straight_delta_s(18.0, ref_up, max_session_speed_ms=30.0)
    assert est_up > 0.3

    # Top-speed cap: faster exit cannot exceed vehicle top speed on flat max-speed straight
    s_flat = np.linspace(0.0, 150.0, 31)
    v_flat = np.full_like(s_flat, 26.0)
    ref_flat = TurnBenchmark(
        turn_index=0,
        turn_name='Flat',
        lap_num=1,
        corner_time_s=4.0,
        straight_time_s=5.77,
        total_time_s=9.77,
        exit_speed_ms=26.0,
        straight_dists_m=s_flat,
        straight_speeds_ms=v_flat,
    )
    est_capped = estimate_straight_delta_s(26.5, ref_flat, max_session_speed_ms=26.5)
    assert abs(est_capped) < 0.12

    # Power-limited + drag straight: v * dv/ds = P/m / v - k * v^2
    p_per_kg = 55.0
    k_drag = 0.004
    ds_fine = 0.5
    s_power = np.arange(0.0, 130.0 + 0.5 * ds_fine, ds_fine)

    def _integrate_power_straight(v0: float) -> Tuple[np.ndarray, float]:
        vs = np.empty_like(s_power)
        vs[0] = v0
        for idx in range(s_power.size - 1):
            a_cur = (p_per_kg / vs[idx]) - (k_drag * (vs[idx] ** 2))
            vs[idx + 1] = math.sqrt(max(4.0, (vs[idx] ** 2) + 2.0 * a_cur * ds_fine))
        inv = 1.0 / vs
        elapsed = float(np.sum(0.5 * (inv[:-1] + inv[1:]) * np.diff(s_power)))
        return vs, elapsed

    v_pow_ref, t_pow_ref = _integrate_power_straight(17.0)
    _, t_pow_curr = _integrate_power_straight(15.0)
    true_delta_s = t_pow_curr - t_pow_ref
    ref_power = TurnBenchmark(
        turn_index=0,
        turn_name='PowerDrag',
        lap_num=1,
        corner_time_s=4.0,
        straight_time_s=t_pow_ref,
        total_time_s=4.0 + t_pow_ref,
        exit_speed_ms=17.0,
        straight_dists_m=s_power,
        straight_speeds_ms=v_pow_ref,
    )
    est_power = estimate_straight_delta_s(15.0, ref_power, max_session_speed_ms=30.0)
    assert abs(est_power - true_delta_s) < 0.025


def _simulate_lap_into_engine(
    engine: LiveFeedbackEngine,
    t_start: float,
    lap_length: float,
    speed_fn: Any,
    s_start: float = 1.0,
    dt: float = 0.01,
) -> Tuple[float, float, List[Any], List[Any]]:
    t = t_start
    s = s_start
    exits: List[Any] = []
    completes: List[Any] = []
    while s < lap_length:
        v = float(speed_fn(s))
        x, z = _circle_xy_at_dist(s, lap_length=lap_length)
        ev, cev = engine.process_sample(time_s=t, x=x, z=z, speed_ms=v, is_live=True)
        exits.extend(ev)
        completes.extend(cev)
        s += v * dt
        t += dt
    # Step across S/F line into next lap
    s_wrap = s - lap_length
    v = float(speed_fn(s_wrap))
    x, z = _circle_xy_at_dist(s_wrap, lap_length=lap_length)
    ev, cev = engine.process_sample(time_s=t, x=x, z=z, speed_ms=v, is_live=True)
    exits.extend(ev)
    completes.extend(cev)
    return t + dt, s_wrap + v * dt, exits, completes


def test_live_feedback_engine_multi_lap_and_spin_guard() -> None:
    origin = rfactor.get_track_origin('Rowrah')
    lap_len = 1000.0
    track = parse_track_payload(_make_circle_track_payload(origin, lap_length=lap_len))
    store = BenchmarkStore()
    engine = LiveFeedbackEngine(track=track, origin=origin, benchmark_store=store)

    def speed_profile(base_corner_v: float, exit_v: float, accel: float = 1.5) -> Any:
        def _fn(s: float) -> float:
            if 100.0 <= s < 200.0:
                frac = (s - 100.0) / 100.0
                return base_corner_v + frac * (exit_v - base_corner_v)
            if 200.0 <= s < 450.0:
                return math.sqrt(exit_v ** 2 + 2.0 * accel * (s - 200.0))
            return 22.0
        return _fn

    # Lap 1: baseline (Turn 1 finishes at 450m; Turn 2 straight wraps past S/F to 100m on Lap 2)
    t1, s1, exits1, comps1 = _simulate_lap_into_engine(
        engine, 0.0, lap_len, speed_profile(16.0, 18.0)
    )
    assert len(exits1) == 2
    assert all(not e.has_benchmark for e in exits1)
    assert len(comps1) == 1
    assert store.get(0) is not None and store.get(1) is None
    best_t1_lap1 = store.get(0).total_time_s  # type: ignore[union-attr]

    # Lap 2: slower Turn 1 corner + slower exit speed (18 -> 16 m/s)
    # Turn 2 Lap 1 benchmark finishes at 100m, so both Turn 1 and Turn 2 exit with benchmarks!
    t2, s2, exits2, comps2 = _simulate_lap_into_engine(
        engine, t1, lap_len, speed_profile(14.5, 16.0), s_start=s1
    )
    assert store.get(1) is not None
    assert len(exits2) == 2 and all(e.has_benchmark for e in exits2)
    assert len(comps2) == 2
    t1_exit = [e for e in exits2 if e.turn_index == 0][0]
    t1_comp = [c for c in comps2 if c.turn_index == 0][0]
    assert t1_exit.has_benchmark
    assert (t1_exit.corner_delta_s or 0.0) > 0.3
    assert (t1_exit.pred_straight_delta_s or 0.0) > 0.4
    assert (t1_exit.pred_total_delta_s or 0.0) > 0.7
    assert not t1_exit.is_new_best_predicted
    assert t1_comp.actual_total_delta_s is not None
    assert abs((t1_exit.pred_total_delta_s or 0.0) - t1_comp.actual_total_delta_s) < 0.05
    assert not t1_comp.benchmark_updated
    assert math.isclose(store.get(0).total_time_s, best_t1_lap1)  # type: ignore[union-attr]

    # Lap 3: faster Turn 1 corner + faster exit speed -> predicted PB and updates benchmark
    t3, _s3, exits3, comps3 = _simulate_lap_into_engine(
        engine, t2, lap_len, speed_profile(17.5, 19.5), s_start=s2
    )
    t1_exit3 = [e for e in exits3 if e.turn_index == 0][0]
    t1_comp3 = [c for c in comps3 if c.turn_index == 0][0]
    assert t1_exit3.is_new_best_predicted
    assert (t1_exit3.pred_total_delta_s or 0.0) < -0.3
    assert t1_comp3.benchmark_updated
    assert store.get(0).total_time_s < best_t1_lap1  # type: ignore[union-attr]

    # Lap 4: spin/stop mid-Turn 1 (< 1.5 m/s) invalidates active corner pass
    best_before_spin = store.get(0).total_time_s  # type: ignore[union-attr]
    for k in range(25):
        s_pos = 120.0 + float(k) * 0.2
        x, z = _circle_xy_at_dist(s_pos, lap_len)
        spd = 14.0 if k < 5 else 0.8
        engine.process_sample(time_s=t3 + k * 0.05, x=x, z=z, speed_ms=spd)
    x_exit, z_exit = _circle_xy_at_dist(205.0, lap_len)
    ev_spin, _ = engine.process_sample(time_s=t3 + 1.5, x=x_exit, z=z_exit, speed_ms=15.0)
    assert ev_spin == []
    assert math.isclose(store.get(0).total_time_s, best_before_spin)  # type: ignore[union-attr]


def test_stream_server_chunked_rollover_and_burst_suppression() -> None:
    origin = rfactor.get_track_origin('Rowrah')
    lap_len = 1000.0
    track = parse_track_payload(_make_circle_track_payload(origin, lap_length=lap_len))

    fetched_calls: List[Tuple[str, str, str]] = []
    played_cues: List[float] = []

    class _MockTrackLoader(TrackLoader):
        def fetch(
            self,
            server_url: str,
            track_name: str,
            api_key: str = '',
            timeout: float = 5.0,
        ) -> TrackData:
            fetched_calls.append((server_url, track_name, api_key))
            return track

    class _FakeAudio(AudioCuePlayer):
        def play_turn_cue(
            self,
            delta_s: float,
            new_best_threshold_s: Optional[float] = None,
            max_loss_s: Optional[float] = None,
        ) -> None:
            played_cues.append(delta_s)

    controller = LiveFeedbackController(
        server_url='https://example.test',
        track_loader=_MockTrackLoader(),
        audio=_FakeAudio(),
        min_cue_interval_s=0.0,
    )
    server = LiveStreamServer(
        host='127.0.0.1',
        port=0,
        on_header=controller.on_header,
        on_samples=controller.on_samples,
    )
    server.start()
    try:
        channels = [
            {'name': 'Time', 'scale': 0.001},
            {'name': 'x', 'scale': 0.001},
            {'name': 'z', 'scale': 0.001},
            {'name': 'Speed', 'scale': 0.01},
        ]
        scales = [float(ch['scale']) for ch in channels]
        meta = {
            'Track name': 'Rowrah',
            'Date': '2026-11-16',
            'Time': '20:00:00',
            'Driver name': 'Test Driver',
            'League': 'kartsim',
            'Class': 'cadet',
            'Session': 'Practice',
        }

        def send_stream_connection(
            sample_rows: List[List[float]],
            burst_all: bool = False,
        ) -> str:
            with socket.create_connection(('127.0.0.1', server.bound_port), timeout=5.0) as sock:
                req_hdr = (
                    'POST /api/upload/stream HTTP/1.1\r\n'
                    'Host: 127.0.0.1\r\n'
                    'Content-Type: application/octet-stream\r\n'
                    'Transfer-Encoding: chunked\r\n'
                    'X-API-Key: secret_driver_key\r\n'
                    '\r\n'
                ).encode('ascii')
                sock.sendall(req_hdr)
                sock.sendall(_http_chunk(_frame_brt1_chunk(0x01, b'BRT1')))
                sock.sendall(_http_chunk(_encode_brt1_metadata(meta, channels)))

                base = sample_rows[0]
                if burst_all:
                    blob = bytearray(_encode_brt1_baseline(base))
                    blob.extend(_encode_brt1_delta_rows(base, sample_rows[1:], scales))
                    blob.extend(_frame_brt1_chunk(0xFF, b''))
                    sock.sendall(_http_chunk(bytes(blob)))
                else:
                    sock.sendall(_http_chunk(_encode_brt1_baseline(base)))
                    prev = list(base)
                    for row in sample_rows[1:]:
                        chunk = _encode_brt1_delta_rows(prev, [row], scales)
                        # Account for quantized accumulation just like Brt1StreamEncoder
                        for c, val in enumerate(row):
                            q = int(round((val - prev[c]) / scales[c]))
                            prev[c] += q * scales[c]
                        sock.sendall(_http_chunk(chunk))
                        time.sleep(0.0005)
                    sock.sendall(_http_chunk(_frame_brt1_chunk(0xFF, b'')))

                sock.sendall(b'0\r\n\r\n')
                resp_buf = bytearray()
                while True:
                    part = sock.recv(4096)
                    if not part:
                        break
                    resp_buf.extend(part)
                return resp_buf.decode('utf-8', errors='replace')

        def build_lap_rows(t0: float, speed_ms: float) -> Tuple[float, List[List[float]]]:
            rows: List[List[float]] = []
            t = t0
            s = 1.0
            dt = 0.02
            while s < lap_len:
                x, z = _circle_xy_at_dist(s, lap_len)
                rows.append([t, x, z, speed_ms])
                s += speed_ms * dt
                t += dt
            x_w, z_w = _circle_xy_at_dist(s - lap_len, lap_len)
            rows.append([t, x_w, z_w, speed_ms])
            return t + dt, rows

        # Connection 1: Lap 1 baseline (with 1st half) then rollover mid-session!
        t_after_l1, lap1_rows = build_lap_rows(0.0, 20.0)
        split_idx = len(lap1_rows) // 2
        resp1 = send_stream_connection(lap1_rows[:split_idx], burst_all=False)
        assert '200 OK' in resp1
        assert fetched_calls == [('https://example.test', 'Rowrah', 'secret_driver_key')]

        # Connection 2: 60s rollover resumes Lap 1 and completes Lap 2 live -> preserves benchmarks!
        _, lap2_rows = build_lap_rows(t_after_l1, 18.0)
        resp2 = send_stream_connection(lap1_rows[split_idx:] + lap2_rows, burst_all=False)
        assert '200 OK' in resp2
        # Track should only have been fetched once because rollover kept same session key
        assert len(fetched_calls) == 1
        snap = controller.snapshot()
        assert snap.reconnect_count == 1
        assert len(played_cues) == 2
        assert all(delta > 0.5 for delta in played_cues)

        # Replay burst guard test: big single chunk must populate benchmarks silently (0 audio cues)
        played_cues.clear()
        meta_burst = dict(meta)
        meta_burst['Time'] = '21:00:00'
        meta = meta_burst
        t_b1, burst_lap1 = build_lap_rows(0.0, 20.0)
        _, burst_lap2 = build_lap_rows(t_b1, 18.0)
        resp3 = send_stream_connection(burst_lap1 + burst_lap2, burst_all=True)
        assert '200 OK' in resp3
        assert played_cues == []
        assert controller.snapshot().turn_rows[0].best_total_time_s is not None
    finally:
        server.stop()


def test_live_feedback_app_ui_lifecycle_and_visibility_gating(
    tmp_path: Any,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    tk = pytest.importorskip('tkinter')
    try:
        root = tk.Tk()
    except tk.TclError:
        pytest.skip('No graphical display available for Tkinter')

    if pygame.mixer.get_init() is None:
        try:
            pygame.mixer.init(frequency=44100, size=-16, channels=1, buffer=512)
            pygame.mixer.quit()
        except pygame.error:
            monkeypatch.setenv('SDL_AUDIODRIVER', 'dummy')

    cfg_path = str(tmp_path / 'live_feedback_config.json')
    app_ui = LiveFeedbackApp(
        root,
        port_override=0,
        server_override='https://example.test',
        config_path=cfg_path,
    )
    try:
        root.update()
        assert app_ui._stream_server is not None
        assert app_ui._stream_server.bound_port > 0

        root.withdraw()
        app_ui._window_mapped = False
        app_ui._pause_ui_rendering()
        root.update()
        assert app_ui._ui_timer_id is None
    finally:
        app_ui._on_close()


def test_track_loader_user_agent_and_http_error_detail() -> None:
    captured_reqs: List[urllib.request.Request] = []
    origin = rfactor.get_track_origin('Rowrah')
    sample_payload = _make_circle_track_payload(origin, lap_length=1000.0)
    sample_payload['track_name'] = 'Willow Springs Reverse'

    class _FakeResp:
        def __init__(self, body: bytes) -> None:
            self._body = body

        def read(self) -> bytes:
            return self._body

        def __enter__(self) -> '_FakeResp':
            return self

        def __exit__(self, *_args: Any) -> None:
            return None

    def fake_urlopen(req: urllib.request.Request, timeout: float = 5.0) -> _FakeResp:
        captured_reqs.append(req)
        return _FakeResp(json.dumps(sample_payload).encode('utf-8'))

    loader = TrackLoader()
    with patch('live_feedback.track_loader.urllib.request.urlopen', side_effect=fake_urlopen):
        td = loader.fetch(
            'https://brbrdb.brbrkitten.com',
            'Willow Springs Reverse',
            api_key='test_key',
        )
    assert td.track_name == 'Willow Springs Reverse'
    assert len(captured_reqs) == 1
    assert captured_reqs[0].get_header('User-agent') == 'BrBrDbTelemetry/1.0'
    assert captured_reqs[0].get_header('X-api-key') == 'test_key'

    err_loader = TrackLoader()
    http_err = urllib.error.HTTPError(
        url='https://brbrdb.brbrkitten.com/api/track_data',
        code=403,
        msg='Forbidden',
        hdrs=None,  # type: ignore[arg-type]
        fp=io.BytesIO(b'{"title":"Access denied"}'),
    )
    with patch('live_feedback.track_loader.urllib.request.urlopen', side_effect=http_err):
        with pytest.raises(RuntimeError) as exc_info:
            err_loader.fetch(
                'https://brbrdb.brbrkitten.com',
                'Willow Springs Reverse',
                api_key='test_key',
            )
    err_msg = str(exc_info.value)
    assert 'HTTP 403' in err_msg
    assert 'Access denied' in err_msg


def test_willow_springs_reverse_track_and_error_rollover() -> None:
    ws_origin = rfactor.get_track_origin('Willow Springs Reverse')
    raw_track = _make_circle_track_payload(ws_origin, lap_length=941.87)
    raw_track['track_name'] = 'Willow Springs Reverse'
    raw_track['origin'] = {'lat': 34.87085, 'lon': -118.26726}
    raw_track['turns'] = [
        {'name': 'Esses', 'start': 60, 'apex': [105, 136, 156, 178], 'end': 190},
        {'name': 'Turn 9', 'start': 270, 'apex': [299], 'end': 313},
        {'name': 'Hairpin 1', 'start': 447, 'apex': [494], 'end': 523},
        {'name': 'Hairpin 2', 'start': 599, 'apex': [640], 'end': 666},
        {'name': '90', 'start': 759, 'apex': [774], 'end': 786},
        {'name': 'Hairpin 3', 'start': 839, 'apex': [877], 'end': 900},
    ]

    track = parse_track_payload(raw_track, fallback_name='Willow Springs Reverse')
    assert track.track_name == 'Willow Springs Reverse'
    assert len(track.turns) == 6
    assert track.turns[0].apexes == (105.0, 136.0, 156.0, 178.0)

    origin = resolve_track_origin(
        'kartsim',
        track.track_name,
        'Willow Springs Reverse',
        {},
    )
    assert isinstance(origin, rfactor.RFactorTrackOrigin)

    class _FlakyTrackLoader(TrackLoader):
        def __init__(self) -> None:
            super().__init__()
            self.calls = 0

        def fetch(
            self,
            server_url: str,
            track_name: str,
            api_key: str = '',
            timeout: float = 5.0,
        ) -> TrackData:
            self.calls += 1
            if self.calls == 1:
                raise RuntimeError('HTTP 403 Forbidden: Access denied')
            return track

    class _SilentAudio(AudioCuePlayer):
        def play_turn_cue(
            self,
            delta_s: float,
            new_best_threshold_s: Optional[float] = None,
            max_loss_s: Optional[float] = None,
        ) -> None:
            return None

    flaky_loader = _FlakyTrackLoader()
    controller = LiveFeedbackController(
        server_url='https://example.test',
        track_loader=flaky_loader,
        audio=_SilentAudio(),
    )
    meta = {
        'Track name': 'Willow Springs Reverse',
        'League': 'kartsim',
        'Class': 'KSP_IWC_RE_UK',
        'Driver name': 'Test Driver',
        'Session': 'Practice',
        'Date': '2026-11-16',
        'Time': '20:42:55',
    }
    channels = [
        {'name': 'Time', 'scale': 0.001},
        {'name': 'x', 'scale': 0.001},
        {'name': 'z', 'scale': 0.001},
        {'name': 'Speed', 'scale': 0.01},
    ]

    controller.on_header('sess_1', meta, channels, 'secret_key')
    snap_err = controller.snapshot()
    assert snap_err.track_error is True
    assert 'Access denied' in snap_err.track_status

    controller.on_samples(
        'sess_1',
        [
            DecodedSample(
                time_s=0.01 * i,
                x=0.0,
                z=0.0,
                lat=None,
                lon=None,
                speed_ms=10.0,
                is_live=True,
            )
            for i in range(5)
        ],
    )
    snap_mid = controller.snapshot()
    assert snap_mid.samples_received == 5

    # 60s rollover with same session_key must preserve samples_received and recover!
    controller.on_header('sess_1', meta, channels, 'secret_key')
    snap_ok = controller.snapshot()
    assert snap_ok.track_error is False
    assert snap_ok.samples_received == 5
    assert snap_ok.reconnect_count == 1
    assert len(snap_ok.turn_rows) == 6
    assert 'Loaded Willow Springs Reverse' in snap_ok.track_status


def test_evaluate_session_offline_and_cli(
    tmp_path: Any,
    capsys: pytest.CaptureFixture[str],
) -> None:
    origin = rfactor.get_track_origin('Rowrah')
    lap_len = 1000.0
    track_payload = _make_circle_track_payload(origin, lap_length=lap_len)
    tracks_dir = tmp_path / 'tracks'
    tracks_dir.mkdir()
    track_file = tracks_dir / 'rowrah.json'
    track_file.write_text(json.dumps(track_payload), encoding='utf-8')

    channels = [
        {'name': 'Time', 'scale': 0.001},
        {'name': 'x', 'scale': 0.001},
        {'name': 'z', 'scale': 0.001},
        {'name': 'Speed', 'scale': 0.01},
    ]
    scales = [float(ch['scale']) for ch in channels]
    meta = {
        'Track name': 'Rowrah',
        'Date': '2026-11-16',
        'Time': '21:15:00',
        'Driver name': 'Eval Driver',
        'League': 'kartsim',
        'Class': 'cadet',
        'Session': 'Practice',
    }

    def _lap_speed(base_v: float, exit_v: float, accel: float = 1.5) -> Any:
        def _fn(s: float) -> float:
            if 100.0 <= s < 200.0:
                return base_v + ((s - 100.0) / 100.0) * (exit_v - base_v)
            if 200.0 <= s < 450.0:
                return math.sqrt(exit_v ** 2 + 2.0 * accel * (s - 200.0))
            return 22.0
        return _fn

    rows: List[List[float]] = []
    t_cur = 0.0
    s_cur = 1.0
    dt = 0.02
    for base_v, exit_v in ((16.5, 18.5), (14.5, 16.0), (15.5, 17.0)):
        spd_fn = _lap_speed(base_v, exit_v)
        while s_cur < lap_len:
            x, z = _circle_xy_at_dist(s_cur, lap_len)
            v = float(spd_fn(s_cur))
            rows.append([t_cur, x, z, v])
            s_cur += v * dt
            t_cur += dt
        s_cur -= lap_len

    x_end, z_end = _circle_xy_at_dist(s_cur, lap_len)
    rows.append([t_cur, x_end, z_end, 22.0])

    raw_brt1 = bytearray(_frame_brt1_chunk(0x01, b'BRT1'))
    raw_brt1.extend(_encode_brt1_metadata(meta, channels))
    raw_brt1.extend(_encode_brt1_baseline(rows[0]))
    raw_brt1.extend(_encode_brt1_delta_rows(rows[0], rows[1:], scales))
    raw_brt1.extend(_frame_brt1_chunk(0xFF, b''))

    session_file = tmp_path / 'sample_session.brt1.br'
    session_file.write_bytes(brotli.compress(bytes(raw_brt1)))

    report_causal = evaluate_session.evaluate_brt1_file(
        str(session_file),
        tracks_dir=str(tracks_dir),
        mode='causal',
    )
    assert report_causal.track_name == 'Rowrah'
    assert report_causal.laps_count == 4
    assert len(report_causal.records) >= 3
    assert report_causal.clean_stats.mae_ms < 30.0

    report_fixed = evaluate_session.evaluate_brt1_file(
        str(session_file),
        track_json=str(track_file),
        mode='fixed',
    )
    assert len(report_fixed.records) >= 3
    assert report_fixed.clean_stats.mae_ms < 30.0

    rc = evaluate_session.main(
        [str(session_file), '--tracks-dir', str(tracks_dir), '--mode', 'causal']
    )
    assert rc == 0
    out = capsys.readouterr().out
    assert 'sample_session.brt1.br' in out
    assert 'Clean passes' in out
    assert 'Turn 1' in out


def test_overlay_http_sse_pedals_gaze_and_wraparound_turns() -> None:
    origin = rfactor.get_track_origin('Rowrah')
    lap_len = 1000.0
    raw_track = _make_circle_track_payload(origin, lap_length=lap_len)
    raw_track['turns'] = [
        {'name': 'Final Wrap', 'start': 920.0, 'apex': 980.0, 'end': 40.0},
        {'name': 'Hairpin', 'start': 200.0, 'apex': 250.0, 'end': 300.0},
    ]
    track = parse_track_payload(raw_track)

    class _StubLoader(TrackLoader):
        def fetch(
            self,
            server_url: str,
            track_name: str,
            api_key: str = '',
            timeout: float = 5.0,
        ) -> TrackData:
            return track

    class _SilentAudio(AudioCuePlayer):
        def play_turn_cue(
            self,
            delta_s: float,
            new_best_threshold_s: Optional[float] = None,
            max_loss_s: Optional[float] = None,
        ) -> None:
            return None

    hub = OverlayStateHub()
    controller = LiveFeedbackController(
        server_url='https://example.test',
        track_loader=_StubLoader(),
        audio=_SilentAudio(),
        overlay_hub=hub,
    )
    server = LiveStreamServer(
        host='127.0.0.1',
        port=0,
        on_header=controller.on_header,
        on_samples=controller.on_samples,
        on_gaze_samples=controller.on_gaze_samples,
        overlay_hub=hub,
    )
    server.start()
    try:
        base_url = f'http://127.0.0.1:{server.bound_port}'

        # 1. Verify GET /overlay HTML and omitted widgets/simulator
        with urllib.request.urlopen(f'{base_url}/overlay', timeout=3.0) as resp:
            assert resp.status == 200
            html = resp.read().decode('utf-8')
            assert '<canvas id="hud"' in html
            assert 'state.pedalHist' in html
            assert 'THROTTLE / BRAKE' not in html
            assert 'label: "C"' not in html
            assert 'state.bestTurnsSpeed' in html
            assert 'FULL-LAP SPEED' not in html
            assert '"Current Lap"' not in html
            assert '"Best Lap"' not in html
            assert '"Best Turn"' not in html
            assert 'const px = 0;' in html
            assert 'const py = 0;' in html
            assert 'formatTurnLabel(t)' in html
            assert '"T" + (t.index + 1)' not in html
            assert 'return "T" + num' not in html
            assert 'turn_times' in html
            assert '"TURN"' in html
            assert '"LAST"' in html
            assert '"BEST"' in html
            assert '"DELTA"' in html
            assert 'WAITING FOR TELEMETRY' not in html
            assert '"LAP "' not in html
            assert 'steering_deg' in html
            assert 'STEER_MAX_DEG = 90.0' in html
            assert 'const w = 495;' in html
            assert 'const ph = 344;' in html
            assert 'makeSmoothFadeGradient' in html
            assert 'drawTyreSlide' in html
            assert 'slide_pct' in html
            assert 'SLIDE_SMOOTH_TAU_S' in html
            assert 'slideSmooth' in html
            assert 'Math.round(val) + "%"' not in html
            assert 'const w = 532;' in html
            assert '"Lap"' in html
            assert 'fmtLap(state.lapTimeS)' not in html
            assert '"BEST "' not in html
            assert '"LAST "' not in html
            assert '700 18px' in html
            assert 'GEAR' not in html
            assert 'startDemoLoop' not in html
            assert 'Buckmore Park (DEMO)' not in html

        # 2. Connect an SSE /events reader socket
        sse_sock = socket.create_connection(('127.0.0.1', server.bound_port), timeout=3.0)
        sse_sock.sendall(
            b'GET /events HTTP/1.1\r\nHost: 127.0.0.1\r\nAccept: text/event-stream\r\n\r\n'
        )
        sse_buf = bytearray()
        deadline = time.monotonic() + 2.0
        while b'data: ' not in sse_buf and time.monotonic() < deadline:
            sse_buf.extend(sse_sock.recv(4096))
        assert b'200 OK' in sse_buf
        assert b'"type":"init"' in sse_buf

        # 3. Connect tobii_gaze and tobii_face BEFORE vehicle stream
        gaze_meta = {'Track name': 'Rowrah', 'Driver name': 'Kiber', 'stream': 'tobii_gaze'}
        gaze_ch = [
            {'name': 'Time', 'scale': 0.0001},
            {'name': 'Gaze X', 'scale': 0.0001},
            {'name': 'Gaze Y', 'scale': 0.0001},
        ]
        face_meta = {'Track name': 'Rowrah', 'Driver name': 'Kiber', 'stream': 'tobii_face'}
        face_ch = [{'name': 'Time', 'scale': 0.0001}, {'name': 'Head Yaw', 'scale': 0.01}]

        def _send_one_shot(meta_obj: Dict[str, Any], ch_list: List[Dict[str, Any]], rows: List[List[float]]) -> None:
            sc = [float(c['scale']) for c in ch_list]
            with socket.create_connection(('127.0.0.1', server.bound_port), timeout=3.0) as s:
                s.sendall(
                    (
                        'POST /api/upload/stream HTTP/1.1\r\n'
                        'Host: 127.0.0.1\r\n'
                        'Content-Type: application/octet-stream\r\n'
                        'Transfer-Encoding: chunked\r\n\r\n'
                    ).encode('ascii')
                )
                s.sendall(_http_chunk(_frame_brt1_chunk(0x01, b'BRT1')))
                s.sendall(_http_chunk(_encode_brt1_metadata(meta_obj, ch_list)))
                s.sendall(_http_chunk(_encode_brt1_baseline(rows[0])))
                if len(rows) > 1:
                    s.sendall(_http_chunk(_encode_brt1_delta_rows(rows[0], rows[1:], sc)))
                s.sendall(_http_chunk(_frame_brt1_chunk(0xFF, b'')))
                s.sendall(b'0\r\n\r\n')
                s.recv(4096)

        _send_one_shot(face_meta, face_ch, [[0.1, 4.2]])
        # Vehicle session should NOT have been triggered by tobii_face
        assert controller.snapshot().session_active is False

        # 4. Stream vehicle telemetry (2 full laps + Turn 1 faster on Lap 3) with pedals
        veh_meta = {
            'Track name': 'Rowrah',
            'Date': '2026-11-17',
            'Time': '20:30:00',
            'Driver name': 'Test Driver',
            'League': 'kartsim',
            'Class': 'cadet',
            'Session': 'Practice',
        }
        veh_ch = [
            {'name': 'Time', 'scale': 0.001},
            {'name': 'x', 'scale': 0.001},
            {'name': 'z', 'scale': 0.001},
            {'name': 'Speed', 'scale': 0.01},
            {'name': 'Throttle', 'scale': 0.1},
            {'name': 'Brake', 'scale': 0.1},
            {'name': 'Clutch', 'scale': 0.1},
            {'name': 'Steering Angle', 'scale': 0.05},
            {'name': 'Slide Pct FL', 'scale': 0.1},
            {'name': 'Slide Pct FR', 'scale': 0.1},
            {'name': 'Slide Pct RL', 'scale': 0.1},
            {'name': 'Slide Pct RR', 'scale': 0.1},
        ]
        veh_sc = [float(c['scale']) for c in veh_ch]

        veh_rows: List[List[float]] = []
        t_cur = 0.0
        s_cur = 850.0  # start mid-lap, cross S/F into Lap 2 (clean), then Lap 3
        dt = 0.025
        total_dist_target = 2300.0
        moved = 0.0
        while moved < total_dist_target:
            s_lap = s_cur % lap_len
            # Lap 3 goes faster through wraparound Turn 0 (920..40..200)
            in_wrap_turn = s_lap >= 900.0 or s_lap <= 180.0
            lap_idx = int((s_cur - 0.0) // lap_len)
            v = 22.0 if (lap_idx >= 2 and in_wrap_turn) else 19.0
            thr = 95.0 if s_lap < 880.0 else 0.0
            brk = 0.0 if s_lap < 880.0 else 72.5
            steer = -35.5 if in_wrap_turn else 0.0
            slides = [12.5, 18.0, 25.5, 42.0] if in_wrap_turn else [0.0, 0.0, 0.0, 0.0]
            x, z = _circle_xy_at_dist(s_lap, lap_len)
            veh_rows.append([t_cur, x, z, v, thr, brk, 0.0, steer] + slides)
            ds = v * dt
            s_cur += ds
            moved += ds
            t_cur += dt

        with socket.create_connection(('127.0.0.1', server.bound_port), timeout=5.0) as vsock:
            vsock.sendall(
                (
                    'POST /api/upload/stream HTTP/1.1\r\n'
                    'Host: 127.0.0.1\r\n'
                    'Content-Type: application/octet-stream\r\n'
                    'Transfer-Encoding: chunked\r\n\r\n'
                ).encode('ascii')
            )
            vsock.sendall(_http_chunk(_frame_brt1_chunk(0x01, b'BRT1')))
            vsock.sendall(_http_chunk(_encode_brt1_metadata(veh_meta, veh_ch)))
            vsock.sendall(_http_chunk(_encode_brt1_baseline(veh_rows[0])))
            prev = list(veh_rows[0])
            for row in veh_rows[1:]:
                vsock.sendall(_http_chunk(_encode_brt1_delta_rows(prev, [row], veh_sc)))
                for c, val in enumerate(row):
                    q = int(round((val - prev[c]) / veh_sc[c]))
                    prev[c] += q * veh_sc[c]
            vsock.sendall(_http_chunk(_frame_brt1_chunk(0xFF, b'')))
            vsock.sendall(b'0\r\n\r\n')
            vsock.recv(4096)

        # Send valid gaze, then NaN blink gaze
        _send_one_shot(gaze_meta, gaze_ch, [[0.5, 0.42, 0.31]])
        time.sleep(0.025)
        _send_one_shot(gaze_meta, gaze_ch, [[0.6, float('nan'), float('nan')]])

        # Drain SSE events emitted
        sse_sock.settimeout(0.3)
        end_read = time.monotonic() + 1.0
        while time.monotonic() < end_read:
            try:
                part = sse_sock.recv(8192)
                if not part:
                    break
                sse_buf.extend(part)
            except socket.timeout:
                break

        sse_text = sse_buf.decode('utf-8', errors='replace')
        events = [
            json.loads(line[6:])
            for line in sse_text.splitlines()
            if line.startswith('data: ')
        ]
        ev_types = {e['type'] for e in events}
        assert 'init' in ev_types
        assert 'track' in ev_types
        assert 'best_lap' in ev_types
        assert 'best_turns' in ev_types
        assert 'tick' in ev_types

        best_turn_ev = [e for e in events if e['type'] == 'best_turns'][-1]
        # Wraparound Turn 0 covers indices near start AND end of lap grid!
        speeds_bt = best_turn_ev['speeds']
        assert speeds_bt[0] is not None and speeds_bt[-1] is not None

        ticks = [e for e in events if e['type'] == 'tick']
        assert any(t['gaze'].get('valid') is True for t in ticks)
        assert ticks[-1]['gaze']['valid'] is False
        assert ticks[-1]['segment']['turn_name'] in ('Final Wrap', 'Hairpin')
        assert all(isinstance(t.get('steering_deg'), float) for t in ticks)
        assert any(math.isclose(t['steering_deg'], -35.5, abs_tol=0.1) for t in ticks)
        assert any(math.isclose(t['steering_deg'], 0.0, abs_tol=0.1) for t in ticks)
        assert all(
            isinstance(t.get('slide_pct'), list) and len(t['slide_pct']) == 4
            for t in ticks
        )
        assert any(
            all(
                math.isclose(a, b, abs_tol=0.15)
                for a, b in zip(t['slide_pct'], [12.5, 18.0, 25.5, 42.0])
            )
            for t in ticks
        )
        assert any(
            all(math.isclose(a, 0.0, abs_tol=0.15) for a in t['slide_pct'])
            for t in ticks
        )
        assert controller.snapshot().gaze_samples_received == 2

        last_tt = ticks[-1]['turn_times']
        assert set(last_tt.keys()) == {'0', '1'}
        for turn_k in ('0', '1'):
            assert isinstance(last_tt[turn_k]['last_s'], float)
            assert isinstance(last_tt[turn_k]['best_s'], float)
            assert isinstance(last_tt[turn_k]['delta_s'], float)
        assert any(
            t.get('turn_times', {}).get('0', {}).get('kind') == 'actual'
            for t in ticks
        )
        assert any(
            t.get('turn_times', {}).get('1', {}).get('kind') == 'actual'
            for t in ticks
        )
        assert any(
            t.get('turn_times', {}).get('0', {}).get('live') is True
            for t in ticks
        )

        # Verify direct build_best_turns_speed_grid helper matches populated wraparound
        grid = np.linspace(0.0, lap_len, 200, endpoint=False)
        bm_grid = build_best_turns_speed_grid(
            track, grid, controller._engine.benchmark_store.all_benchmarks()  # type: ignore[union-attr]
        )
        assert bm_grid[0] is not None and bm_grid[-1] is not None
    finally:
        # Active SSE connection still open -> server.stop() must unblock and finish promptly
        t0 = time.monotonic()
        server.stop()
        assert (time.monotonic() - t0) < 2.0
        sse_sock.close()


def test_track_loader_local_fallback(tmp_path: Any) -> None:
    origin = rfactor.get_track_origin('Rowrah')
    payload = _make_circle_track_payload(origin, lap_length=1000.0)
    payload['track_name'] = 'Buckmore Park'
    payload['aliases'] = ['Buckmore Park 2026']
    (tmp_path / 'buckmore_park_2026.json').write_text(
        json.dumps(payload), encoding='utf-8'
    )

    loader = TrackLoader(fallback_tracks_dir=str(tmp_path))
    # Without API key -> resolves directly from local JSON
    td = loader.fetch('https://example.invalid', 'Buckmore Park 2026', api_key='')
    assert td.track_name == 'Buckmore Park'
    assert len(td.turns) == 2

    # With API key but remote HTTP error -> still falls back to local JSON
    loader.clear_cache()
    with patch(
        'live_feedback.track_loader.urllib.request.urlopen',
        side_effect=OSError('offline'),
    ):
        td2 = loader.fetch('https://example.invalid', 'Buckmore Park', api_key='k')
    assert td2.track_name == 'Buckmore Park'


def test_gaze_monocular_fallback_status_and_health() -> None:
    from live_feedback.stream_server import DecodedGazeSample

    hub = OverlayStateHub()
    controller = LiveFeedbackController(server_url='https://example.test', overlay_hub=hub)
    decoded_batches: List[DecodedGazeSample] = []

    def _on_gaze(session_key: str, samples: List[DecodedGazeSample]) -> None:
        decoded_batches.extend(samples)
        controller.on_gaze_samples(session_key, samples)

    server = LiveStreamServer(
        host='127.0.0.1',
        port=0,
        on_header=controller.on_header,
        on_samples=controller.on_samples,
        on_gaze_samples=_on_gaze,
        overlay_hub=hub,
        status_provider=controller.health_status,
    )
    server.start()
    try:
        base_url = f'http://127.0.0.1:{server.bound_port}'
        gaze_meta = {'stream': 'tobii_gaze', 'standby': True}
        gaze_ch = [
            {'name': 'Time', 'scale': 0.0001},
            {'name': 'Gaze X', 'scale': 0.0001},
            {'name': 'Gaze Y', 'scale': 0.0001},
            {'name': 'Gaze Unfiltered X', 'scale': 0.0001},
            {'name': 'Gaze Unfiltered Y', 'scale': 0.0001},
            {'name': 'Left Gaze X', 'scale': 0.0001},
            {'name': 'Left Gaze Y', 'scale': 0.0001},
            {'name': 'Right Gaze X', 'scale': 0.0001},
            {'name': 'Right Gaze Y', 'scale': 0.0001},
        ]
        scales = [float(c['scale']) for c in gaze_ch]
        nan = float('nan')

        def _post_gaze(rows: List[List[float]]) -> None:
            with socket.create_connection(('127.0.0.1', server.bound_port), timeout=3.0) as s:
                s.sendall(
                    (
                        'POST /api/upload/stream HTTP/1.1\r\n'
                        'Host: 127.0.0.1\r\n'
                        'Content-Type: application/octet-stream\r\n'
                        'Transfer-Encoding: chunked\r\n\r\n'
                    ).encode('ascii')
                )
                s.sendall(_http_chunk(_frame_brt1_chunk(0x01, b'BRT1')))
                s.sendall(_http_chunk(_encode_brt1_metadata(gaze_meta, gaze_ch)))
                prev: Optional[List[float]] = None
                for row in rows:
                    needs_baseline = prev is None or any(
                        math.isnan(p) and not math.isnan(v)
                        for p, v in zip(prev, row)
                    )
                    if needs_baseline:
                        s.sendall(_http_chunk(_encode_brt1_baseline(row)))
                    else:
                        assert prev is not None
                        s.sendall(
                            _http_chunk(
                                _encode_brt1_delta_rows(prev, [row], scales)
                            )
                        )
                    prev = list(row)
                s.sendall(_http_chunk(_frame_brt1_chunk(0xFF, b'')))
                s.sendall(b'0\r\n\r\n')
                s.recv(4096)

        _post_gaze([
            [0.01, nan, nan, nan, nan, 0.25, 0.40, 0.35, 0.50],
            [0.02, nan, nan, nan, nan, 0.22, 0.33, nan, nan],
            [0.03, nan, nan, nan, nan, nan, nan, 0.64, 0.52],
            [0.04, nan, nan, nan, nan, nan, nan, nan, nan],
        ])

        assert len(decoded_batches) == 4
        assert decoded_batches[0].gaze_valid is True
        assert math.isclose(decoded_batches[0].gaze_x or 0.0, 0.30, abs_tol=1e-4)
        assert math.isclose(decoded_batches[0].gaze_y or 0.0, 0.45, abs_tol=1e-4)
        assert decoded_batches[1].gaze_valid is True
        assert math.isclose(decoded_batches[1].gaze_x or 0.0, 0.22, abs_tol=1e-4)
        assert math.isclose(decoded_batches[1].gaze_y or 0.0, 0.33, abs_tol=1e-4)
        assert decoded_batches[2].gaze_valid is True
        assert math.isclose(decoded_batches[2].gaze_x or 0.0, 0.64, abs_tol=1e-4)
        assert math.isclose(decoded_batches[2].gaze_y or 0.0, 0.52, abs_tol=1e-4)
        assert decoded_batches[3].gaze_valid is False

        snap_nan = controller.snapshot()
        assert snap_nan.gaze_samples_received == 4
        assert snap_nan.gaze_valid_received == 3
        assert snap_nan.last_gaze_valid is False

        _post_gaze([[0.05, 0.48, 0.51, nan, nan, nan, nan, nan, nan]])
        snap_ok = controller.snapshot()
        assert snap_ok.gaze_samples_received == 5
        assert snap_ok.gaze_valid_received == 4
        assert snap_ok.last_gaze_valid is True

        with urllib.request.urlopen(f'{base_url}/health', timeout=3.0) as resp:
            assert resp.status == 200
            health = json.loads(resp.read().decode('utf-8'))
        assert health['status'] == 'ok'
        assert health['gaze_samples_received'] == 5
        assert health['gaze_valid_received'] == 4
        assert health['last_gaze_valid'] is True
        assert isinstance(health['gaze_age_s'], float)

        bound_p = server.bound_port
        if sys.platform == 'win32':
            dup_srv = LiveStreamServer(host='127.0.0.1', port=bound_p)
            with pytest.raises(OSError):
                dup_srv.start()

        shutdown_req = urllib.request.Request(
            f'{base_url}/api/shutdown',
            data=b'{}',
            headers={'Content-Type': 'application/json'},
            method='POST',
        )
        with urllib.request.urlopen(shutdown_req, timeout=2.0) as sd_resp:
            assert sd_resp.status == 200
            assert json.loads(sd_resp.read().decode('utf-8'))['status'] == 'shutting_down'

        rebound = LiveStreamServer(host='127.0.0.1', port=bound_p)
        deadline = time.monotonic() + 2.0
        while True:
            try:
                rebound.start()
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(0.05)
        try:
            assert rebound.bound_port == bound_p
        finally:
            rebound.stop()
    finally:
        server.stop()


def test_steering_channel_aliases_and_absent_steering() -> None:
    from live_feedback.stream_server import Brt1IncrementalDecoder

    origin = rfactor.get_track_origin('Rowrah')
    track = parse_track_payload(_make_circle_track_payload(origin, lap_length=1000.0))

    for col_name, expected_deg in (
        ('Steering Angle', -42.5),
        ('Steering', 27.25),
        ('Steering Wheel Angle (deg)', 88.0),
    ):
        dec = Brt1IncrementalDecoder()
        channels = [
            {'name': 'Time', 'scale': 0.001},
            {'name': 'Speed', 'scale': 0.01},
            {'name': col_name, 'scale': 0.05},
        ]
        scales = [float(ch['scale']) for ch in channels]
        blob = bytearray(_frame_brt1_chunk(0x01, b'BRT1'))
        blob.extend(_encode_brt1_metadata({'Track name': 'Rowrah'}, channels))
        blob.extend(_encode_brt1_baseline([0.0, 15.0, expected_deg]))
        blob.extend(
            _encode_brt1_delta_rows(
                [0.0, 15.0, expected_deg],
                [[0.02, 15.5, expected_deg + 1.0]],
                scales,
            )
        )
        blob.extend(_frame_brt1_chunk(0xFF, b''))
        dec.feed(bytes(blob))
        _meta, samples, eos = dec.pop_chunks()
        assert eos is True
        assert len(samples) == 2
        assert samples[0].steering_deg == pytest.approx(expected_deg, abs=0.06)
        assert samples[1].steering_deg == pytest.approx(expected_deg + 1.0, abs=0.06)

    # Stream omitting steering yields steering_deg=None, and set_track clears prior value
    dec_no_steer = Brt1IncrementalDecoder()
    channels_no_steer = [
        {'name': 'Time', 'scale': 0.001},
        {'name': 'Speed', 'scale': 0.01},
    ]
    blob2 = bytearray(_frame_brt1_chunk(0x01, b'BRT1'))
    blob2.extend(_encode_brt1_metadata({'Track name': 'Rowrah'}, channels_no_steer))
    blob2.extend(_encode_brt1_baseline([0.0, 15.0]))
    dec_no_steer.feed(bytes(blob2))
    _meta2, samples2, _eos2 = dec_no_steer.pop_chunks()
    assert len(samples2) == 1
    assert samples2[0].steering_deg is None

    hub = OverlayStateHub()
    client_q, _init_raw = hub.register_client()
    try:
        hub.set_track(track)
        with patch(
            'live_feedback.overlay.time.monotonic',
            side_effect=[100.0, 100.1, 100.2],
        ):
            hub.on_vehicle_sample(
                time_s=0.1,
                curr_dist_m=10.0,
                speed_ms=15.0,
                throttle_pct=80.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=1,
                exit_events=[],
                complete_events=[],
                benchmark_store=None,
                is_live=True,
                steering_deg=None,
            )
            hub.on_vehicle_sample(
                time_s=0.2,
                curr_dist_m=12.0,
                speed_ms=15.5,
                throttle_pct=85.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=1,
                exit_events=[],
                complete_events=[],
                benchmark_store=None,
                is_live=True,
                steering_deg=-18.5,
            )
            hub.set_track(track)
            hub.on_vehicle_sample(
                time_s=0.3,
                curr_dist_m=14.0,
                speed_ms=16.0,
                throttle_pct=90.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=1,
                exit_events=[],
                complete_events=[],
                benchmark_store=None,
                is_live=True,
                steering_deg=None,
            )

        msgs: List[Dict[str, Any]] = []
        while not client_q.empty():
            raw = client_q.get_nowait()
            if raw is not None:
                msgs.append(json.loads(raw))
        tick_msgs = [m for m in msgs if m['type'] == 'tick']
        assert len(tick_msgs) == 3
        assert tick_msgs[0]['steering_deg'] is None
        assert tick_msgs[1]['steering_deg'] == pytest.approx(-18.5, abs=0.01)
        assert tick_msgs[2]['steering_deg'] is None
    finally:
        hub.unregister_client(client_q)


def test_slide_pct_decoding_clamping_and_reset() -> None:
    from live_feedback.stream_server import Brt1IncrementalDecoder

    origin = rfactor.get_track_origin('Rowrah')
    track = parse_track_payload(_make_circle_track_payload(origin, lap_length=1000.0))

    dec = Brt1IncrementalDecoder()
    channels = [
        {'name': 'Time', 'scale': 0.001},
        {'name': 'Speed', 'scale': 0.01},
        {'name': 'Slide Pct FL', 'scale': 0.1},
        {'name': 'Slide Pct FR', 'scale': 0.1},
        {'name': 'Slide Pct RL', 'scale': 0.1},
        {'name': 'Slide Pct RR', 'scale': 0.1},
    ]
    scales = [float(ch['scale']) for ch in channels]
    blob = bytearray(_frame_brt1_chunk(0x01, b'BRT1'))
    blob.extend(_encode_brt1_metadata({'Track name': 'Rowrah'}, channels))
    blob.extend(_encode_brt1_baseline([0.0, 18.0, 5.2, 12.8, 24.4, 67.1]))
    blob.extend(
        _encode_brt1_delta_rows(
            [0.0, 18.0, 5.2, 12.8, 24.4, 67.1],
            [[0.02, 18.5, 6.0, 14.0, 26.0, 70.0]],
            scales,
        )
    )
    blob.extend(_frame_brt1_chunk(0xFF, b''))
    dec.feed(bytes(blob))
    _meta, samples, eos = dec.pop_chunks()
    assert eos is True
    assert len(samples) == 2
    assert samples[0].slide_fl_pct == pytest.approx(5.2, abs=0.11)
    assert samples[0].slide_fr_pct == pytest.approx(12.8, abs=0.11)
    assert samples[0].slide_rl_pct == pytest.approx(24.4, abs=0.11)
    assert samples[0].slide_rr_pct == pytest.approx(67.1, abs=0.11)
    assert samples[1].slide_rr_pct == pytest.approx(70.0, abs=0.11)

    dec_absent = Brt1IncrementalDecoder()
    channels_absent = [
        {'name': 'Time', 'scale': 0.001},
        {'name': 'Speed', 'scale': 0.01},
    ]
    blob_absent = bytearray(_frame_brt1_chunk(0x01, b'BRT1'))
    blob_absent.extend(_encode_brt1_metadata({'Track name': 'Rowrah'}, channels_absent))
    blob_absent.extend(_encode_brt1_baseline([0.0, 18.0]))
    dec_absent.feed(bytes(blob_absent))
    _m2, s2, _e2 = dec_absent.pop_chunks()
    assert len(s2) == 1
    assert s2[0].slide_fl_pct is None
    assert s2[0].slide_fr_pct is None
    assert s2[0].slide_rl_pct is None
    assert s2[0].slide_rr_pct is None

    hub = OverlayStateHub()
    client_q, _init_raw = hub.register_client()
    try:
        hub.set_track(track)
        with patch(
            'live_feedback.overlay.time.monotonic',
            side_effect=[100.0, 100.1, 100.2],
        ):
            hub.on_vehicle_sample(
                time_s=0.1,
                curr_dist_m=10.0,
                speed_ms=15.0,
                throttle_pct=80.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=1,
                exit_events=[],
                complete_events=[],
                benchmark_store=None,
                is_live=True,
            )
            hub.on_vehicle_sample(
                time_s=0.2,
                curr_dist_m=12.0,
                speed_ms=15.5,
                throttle_pct=85.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=1,
                exit_events=[],
                complete_events=[],
                benchmark_store=None,
                is_live=True,
                slide_fl_pct=-5.0,
                slide_fr_pct=42.34,
                slide_rl_pct=115.0,
                slide_rr_pct=None,
            )
            hub.set_track(track)
            hub.on_vehicle_sample(
                time_s=0.3,
                curr_dist_m=14.0,
                speed_ms=16.0,
                throttle_pct=90.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=1,
                exit_events=[],
                complete_events=[],
                benchmark_store=None,
                is_live=True,
            )

        msgs: List[Dict[str, Any]] = []
        while not client_q.empty():
            raw = client_q.get_nowait()
            if raw is not None:
                msgs.append(json.loads(raw))
        tick_msgs = [m for m in msgs if m['type'] == 'tick']
        assert len(tick_msgs) == 3
        assert tick_msgs[0]['slide_pct'] is None
        assert tick_msgs[1]['slide_pct'] == [0.0, 42.3, 100.0, None]
        assert tick_msgs[2]['slide_pct'] is None
    finally:
        hub.unregister_client(client_q)


def test_live_turn_and_lap_deltas() -> None:
    origin = rfactor.get_track_origin('Rowrah')
    lap_len = 1000.0
    track = parse_track_payload(_make_circle_track_payload(origin, lap_length=lap_len))
    store = BenchmarkStore()
    engine = LiveFeedbackEngine(track=track, origin=origin, benchmark_store=store)

    def _step(t_s: float, dist_m: float, spd: float) -> Tuple[List[Any], List[Any]]:
        x, z = _circle_xy_at_dist(dist_m % lap_len, lap_len)
        return engine.process_sample(time_s=t_s, x=x, z=z, speed_ms=spd, is_live=True)

    # Lap 1: baseline pass through Turn 1 (100..200m) + straight (200..450m) at 20 m/s
    t_cur = 0.0
    s_cur = 1.0
    dt = 0.05
    corner_live_l1: List[Dict[int, float]] = []
    while s_cur <= 460.0:
        _step(t_cur, s_cur, 20.0)
        if 110.0 <= s_cur <= 440.0:
            corner_live_l1.append(engine.compute_live_turn_deltas())
        s_cur += 20.0 * dt
        t_cur += dt
    assert all(d == {} for d in corner_live_l1)
    assert store.get(0) is not None

    # Complete Lap 1 around the rest of the circle
    while s_cur < lap_len:
        _step(t_cur, s_cur, 20.0)
        s_cur += 20.0 * dt
        t_cur += dt

    # Lap 2: slower pass (15 m/s in Turn 1 + straight) -> live delta > 0 and grows
    s_cur -= lap_len
    mid_corner_deltas: List[float] = []
    mid_straight_deltas: List[float] = []
    completed_t0 = False
    while s_cur <= 460.0:
        spd = 15.0 if 90.0 <= s_cur <= 455.0 else 20.0
        _ev, cev = _step(t_cur, s_cur, spd)
        live = engine.compute_live_turn_deltas()
        if 125.0 <= s_cur <= 190.0 and 0 in live:
            mid_corner_deltas.append(live[0])
        if 220.0 <= s_cur <= 440.0 and 0 in live:
            mid_straight_deltas.append(live[0])
        if any(c.turn_index == 0 for c in cev):
            completed_t0 = True
            assert 0 not in live
        s_cur += spd * dt
        t_cur += dt
    assert completed_t0 is True
    assert len(mid_corner_deltas) >= 3
    assert len(mid_straight_deltas) >= 5
    assert mid_corner_deltas[0] > 0.0 and mid_corner_deltas[-1] > mid_corner_deltas[0]
    assert mid_straight_deltas[-1] > mid_corner_deltas[-1]

    while s_cur < lap_len:
        _step(t_cur, s_cur, 20.0)
        s_cur += 20.0 * dt
        t_cur += dt

    # Lap 3: faster pass (25 m/s) -> live delta < 0 mid-corner & mid-straight, then spin clears it
    s_cur -= lap_len
    fast_corner_deltas: List[float] = []
    fast_straight_deltas: List[float] = []
    while s_cur <= 260.0:
        spd = 25.0 if 90.0 <= s_cur <= 260.0 else 20.0
        _step(t_cur, s_cur, spd)
        live = engine.compute_live_turn_deltas()
        if 130.0 <= s_cur <= 190.0 and 0 in live:
            fast_corner_deltas.append(live[0])
        if 215.0 <= s_cur <= 255.0 and 0 in live:
            fast_straight_deltas.append(live[0])
        s_cur += spd * dt
        t_cur += dt
    assert len(fast_corner_deltas) >= 2 and all(d < 0.0 for d in fast_corner_deltas)
    assert len(fast_straight_deltas) >= 2 and all(d < 0.0 for d in fast_straight_deltas)
    assert fast_straight_deltas[-1] < fast_corner_deltas[-1]

    # Spin (< 1.5 m/s) invalidates active pass and clears live turn deltas
    _step(t_cur, s_cur + 0.5, 0.8)
    assert engine.compute_live_turn_deltas() == {}

    # OverlayStateHub: live lap delta across slow dip, dirty lap promotion guard, pause reset,
    # and live turn delta overlay without clobbering committed turn_times.
    hub = OverlayStateHub()
    client_q, _init_raw = hub.register_client()
    try:
        hub.set_track(track)
        with patch(
            'live_feedback.overlay.time.monotonic',
            side_effect=[float(i) for i in range(100, 300)],
        ):
            # Initial sample before S/F, then Lap 1 clean at 20 m/s (50.0s)
            t_h = 0.0
            hub.on_vehicle_sample(
                time_s=t_h,
                curr_dist_m=990.0,
                speed_ms=20.0,
                throttle_pct=100.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=1,
                exit_events=[],
                complete_events=[],
                benchmark_store=store,
                is_live=True,
            )
            t_h += 1.0
            d_h = 10.0  # cross S/F -> t_sf = 0.5, start clean Lap 1
            hub.on_vehicle_sample(
                time_s=t_h,
                curr_dist_m=d_h,
                speed_ms=20.0,
                throttle_pct=100.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=2,
                exit_events=[],
                complete_events=[],
                benchmark_store=store,
                is_live=True,
            )
            while d_h + 20.0 < lap_len:
                d_h += 20.0
                t_h += 1.0
                hub.on_vehicle_sample(
                    time_s=t_h,
                    curr_dist_m=d_h,
                    speed_ms=20.0,
                    throttle_pct=100.0,
                    brake_pct=0.0,
                    clutch_pct=0.0,
                    lap_num=2,
                    exit_events=[],
                    complete_events=[],
                    benchmark_store=store,
                    is_live=True,
                )
            # Cross S/F at 10m -> finishes clean 50.0s Lap 1 (t_sf = 50.5)
            t_h += 1.0
            d_h = 10.0
            hub.on_vehicle_sample(
                time_s=t_h,
                curr_dist_m=d_h,
                speed_ms=20.0,
                throttle_pct=100.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=3,
                exit_events=[],
                complete_events=[],
                benchmark_store=store,
                is_live=True,
            )

            # Lap 2: slower up to 110m (6.0s vs 5.5s -> positive delta), then brief slow dip (<1.5 m/s)
            for _ in range(5):
                d_h += 18.0
                t_h += 1.0
                hub.on_vehicle_sample(
                    time_s=t_h,
                    curr_dist_m=d_h,
                    speed_ms=18.0,
                    throttle_pct=80.0,
                    brake_pct=0.0,
                    clutch_pct=0.0,
                    lap_num=3,
                    exit_events=[],
                    complete_events=[],
                    benchmark_store=store,
                    is_live=True,
                )
            t_h += 0.5
            d_h = 110.0
            hub.on_vehicle_sample(
                time_s=t_h,
                curr_dist_m=d_h,
                speed_ms=18.0,
                throttle_pct=80.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=3,
                exit_events=[],
                complete_events=[],
                benchmark_store=store,
                is_live=True,
                live_turn_deltas={0: -0.123},
            )
            t_h += 0.5
            d_h = 110.5
            hub.on_vehicle_sample(
                time_s=t_h,
                curr_dist_m=d_h,
                speed_ms=1.0,
                throttle_pct=0.0,
                brake_pct=50.0,
                clutch_pct=0.0,
                lap_num=3,
                exit_events=[],
                complete_events=[],
                benchmark_store=store,
                is_live=True,
                live_turn_deltas={},
            )
            # Cross S/F fast after dirty dip -> last_lap_s updates, best_lap_s stays 50.0s
            while d_h + 33.0 < lap_len:
                d_h += 33.0
                t_h += 1.0
                hub.on_vehicle_sample(
                    time_s=t_h,
                    curr_dist_m=d_h,
                    speed_ms=33.0,
                    throttle_pct=100.0,
                    brake_pct=0.0,
                    clutch_pct=0.0,
                    lap_num=3,
                    exit_events=[],
                    complete_events=[],
                    benchmark_store=store,
                    is_live=True,
                )
            t_h += 1.0
            d_h = 10.0
            hub.on_vehicle_sample(
                time_s=t_h,
                curr_dist_m=d_h,
                speed_ms=33.0,
                throttle_pct=100.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=4,
                exit_events=[],
                complete_events=[],
                benchmark_store=store,
                is_live=True,
            )
            # Pause (dt > 2.0) clears lap_delta_s
            t_h += 3.0
            hub.on_vehicle_sample(
                time_s=t_h,
                curr_dist_m=30.0,
                speed_ms=20.0,
                throttle_pct=100.0,
                brake_pct=0.0,
                clutch_pct=0.0,
                lap_num=4,
                exit_events=[],
                complete_events=[],
                benchmark_store=store,
                is_live=True,
            )

        msgs: List[Dict[str, Any]] = []
        while not client_q.empty():
            raw = client_q.get_nowait()
            if raw is not None:
                msgs.append(json.loads(raw))
        ticks = [m for m in msgs if m['type'] == 'tick']
        # After clean Lap 1 promoted, slower sample at 110m has positive lap_delta_s and live turn 0 delta
        slow_idx = next(
            i for i, m in enumerate(ticks)
            if m.get('turn_times', {}).get('0', {}).get('live') is True
        )
        assert ticks[slow_idx]['best_lap_s'] == pytest.approx(50.0, abs=0.2)
        assert (ticks[slow_idx]['lap_delta_s'] or 0.0) > 0.3
        assert ticks[slow_idx]['turn_times']['0']['delta_s'] == pytest.approx(-0.123, abs=0.002)
        # Brief slow dip right after still has numeric lap_delta_s and clears un-committed live turn 0
        dip_tick = ticks[slow_idx + 1]
        assert isinstance(dip_tick['lap_delta_s'], float)
        assert '0' not in dip_tick['turn_times']
        # Dirty fast lap completed at S/F updated last_lap_s without replacing 50.0s best_lap_s
        pause_tick = ticks[-1]
        assert pause_tick['best_lap_s'] == pytest.approx(50.0, abs=0.2)
        assert (pause_tick['last_lap_s'] or 99.0) < 40.0
        assert pause_tick['lap_delta_s'] is None
    finally:
        hub.unregister_client(client_q)
