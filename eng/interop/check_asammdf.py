#!/usr/bin/env python3
"""Interoperability check between Mdf4Net and asammdf, in both directions.

    check_asammdf.py [--configuration Release] [--keep DIR] [--stock-420]

1. Mdf4Net -> asammdf: tools/Mdf4Net.InteropProbe writes one .mf4 per scenario plus a .json with
   the values any conforming reader must see. asammdf opens each file and every channel (and CAN
   frame) is compared with the JSON. For interleaved VLSD, mdfr checks both samples at their
   original lengths, including the short case that asammdf truncates (issue #77).
2. asammdf -> Mdf4Net: this script writes files with asammdf (data types, conversions, strings,
   several groups, compression, MDF 4.20) plus a .json each, and the probe's `verify` command
   reads them with Mdf4Net and compares. Two files (raw_virtual_group, raw_remote_master) hold
   constructs neither writer produces with record-oriented data; they are laid out by hand and
   checked against asammdf's reading of them.

asammdf is the most widely used open MDF implementation and is independent of this code base, so
agreement in both directions is the strongest conformance evidence available without the ASAM
specification's own test suite. The asammdf version is pinned in eng/interop/requirements.txt.

Use --stock-420 to test the installed reader without the column storage workaround.
Exit code 0 when all selected checks pass.
"""

import argparse
import xml.etree.ElementTree as ET
import json
import math
import subprocess
import sys
import tempfile
import struct
from datetime import datetime, timedelta, timezone
from io import BytesIO
from pathlib import Path
from unittest.mock import patch

import numpy as np
from asammdf import MDF, Signal, Source, __version__ as asammdf_version
from asammdf.blocks.v4_blocks import ChannelConversion, EventBlock, ListData
from asammdf.blocks import v4_constants as v4c
from mdfr import Mdfr

REPOSITORY_ROOT = Path(__file__).resolve().parent.parent.parent
PROBE = REPOSITORY_ROOT / 'tools' / 'Mdf4Net.InteropProbe' / 'Mdf4Net.InteropProbe.csproj'
COLUMN_SCENARIOS = ('columns_v420_plain', 'columns_v420_transposed')
STORAGE_420 = (*COLUMN_SCENARIOS, 'types_v420')


def run_probe(configuration: str, command: str, directory: Path) -> int:
    result = subprocess.run(
        ['dotnet', 'run', '--project', str(PROBE), '-c', configuration, '--', command, str(directory)],
        cwd=REPOSITORY_ROOT)
    return result.returncode


# --- Mdf4Net -> asammdf --------------------------------------------------------------------------

def as_python(sample):
    """One asammdf sample as int/float, str or bytes."""
    if isinstance(sample, (bytes, bytearray)):
        return bytes(sample)
    if isinstance(sample, np.ndarray):
        return sample.astype(np.uint8).tobytes()
    if isinstance(sample, (np.bytes_,)):
        return bytes(sample)
    if isinstance(sample, (np.str_, str)):
        return str(sample)
    if isinstance(sample, (np.floating, float)):
        return float(sample)
    if isinstance(sample, (np.complexfloating, complex)):
        return complex(sample)
    if isinstance(sample, (np.integer, int)):
        return int(sample)
    return sample


def same(actual, expected) -> bool:
    if isinstance(expected, dict) and 'complex' in expected:
        real, imaginary = expected['complex']
        return isinstance(actual, complex) and same(actual.real, real) and same(actual.imag, imaginary)
    if isinstance(expected, dict) and 'float' in expected:
        # JSON has no NaN or infinity; they travel as {"float": "NaN"}.
        wanted = float(expected['float'])
        return isinstance(actual, (int, float)) and (math.isnan(wanted) and math.isnan(actual) or actual == wanted)
    if isinstance(expected, dict):
        wanted = bytes.fromhex(expected['hex'])
        # asammdf returns variable-length byte arrays as one 2-D array, zero-padded to the
        # longest sample, so a shorter sample comes back with trailing zeros.
        return isinstance(actual, bytes) and actual[:len(wanted)] == wanted and not actual[len(wanted):].strip(b'\0')
    if isinstance(expected, str):
        if isinstance(actual, bytes):
            actual = actual.rstrip(b'\0').decode('utf-8')
        return actual == expected
    if isinstance(actual, (int, float)):
        return math.isclose(float(actual), float(expected), rel_tol=1e-9, abs_tol=1e-9)
    return False


def check_with_asammdf(mf4: Path, expected: dict, *, from_memory: bool, workaround: bool) -> list:
    problems = []
    if workaround:
        # Only the pinned reader's path-based check uses the workaround for #81.
        with patch.object(ListData, 'self', property(lambda block: block), create=True):
            mdf = MDF(mf4)
    else:
        mdf = MDF(BytesIO(mf4.read_bytes()) if from_memory else mf4)
    with mdf:
        if expected.get('start'):
            wanted = datetime.fromisoformat(expected['start'])
            # asammdf converts the nanoseconds through a double: a few microseconds near 2500.
            actual = mdf.header.start_time
            if abs(actual.timestamp() - wanted.timestamp()) > 4e-6 or actual.utcoffset() != wanted.utcoffset():
                problems.append(f'start time {mdf.header.start_time.isoformat()}, expected {wanted.isoformat()}')
        for channel in expected['channels']:
            label = f"{channel['group']}/{channel['name']}"
            invalid = [value is None for value in channel['values']]
            try:
                signal = mdf.get(channel['name'], group=channel['group'], ignore_invalidation_bits=any(invalid))
            except Exception as error:  # asammdf raises several types for a missing channel
                problems.append(f'{label}: asammdf cannot read it ({error})')
                continue

            unit = channel.get('unit') or ''
            if signal.unit != unit:
                problems.append(f"{label}: unit {signal.unit!r}, expected {unit!r}")
            if len(signal.samples) != len(channel['values']):
                problems.append(f"{label}: {len(signal.samples)} samples, expected {len(channel['values'])}")
                continue
            if len(signal.timestamps) != len(channel['timestamps']) or not np.allclose(
                    signal.timestamps, channel['timestamps'], rtol=1e-12, atol=1e-12):
                problems.append(f'{label}: time stamps differ')
            mask = signal.invalidation_bits
            if (any(invalid) or mask is not None) and not np.array_equal(mask, invalid):
                problems.append(f'{label}: invalidation bits differ')
            for index, (sample, value) in enumerate(zip(signal.samples, channel['values'])):
                if value is None:
                    continue
                actual = as_python(sample)
                if not same(actual, value):
                    problems.append(f'{label}[{index}]: {actual!r}, expected {value!r}')
                    break

        if expected.get('can'):
            problems += check_can(mdf, expected['can'])
            if mf4.stem == 'can_pdo':
                problems += check_dbc_decoding(mdf, expected['can'])
        if 'events' in expected:
            if len(mdf.events) != len(expected['events']):
                problems.append(f"{len(mdf.events)} events, expected {len(expected['events'])}")
            for index, (event, wanted) in enumerate(zip(mdf.events, expected['events'])):
                actual = (event.event_type, event.name or None, event.comment or None, event.range_type, event.cause)
                details = (wanted['type'], wanted['name'], wanted['comment'], wanted['range'], wanted['cause'])
                if actual != details or not math.isclose(event.sync_base * event.sync_factor, wanted['time']):
                    problems.append(f'event {index}: {actual}, expected {details} at {wanted["time"]}')
            if len(mdf.events) == 3 and mdf.events[2].range_start_ev_addr != mdf.events[1].address:
                problems.append('the end event does not refer to the beginning')
        if 'attachments' in expected:
            if len(mdf.attachments) != len(expected['attachments']):
                problems.append(f"{len(mdf.attachments)} attachments, expected {len(expected['attachments'])}")
            for index, (attachment, wanted) in enumerate(zip(mdf.attachments, expected['attachments'])):
                embedded = bool(attachment.flags & v4c.FLAG_AT_EMBEDDED)
                actual = (attachment.file_name, attachment.mime, attachment.comment or None, embedded)
                details = (wanted['name'], wanted['mime'], wanted['comment'], wanted['data'] is not None)
                if actual != details:
                    problems.append(f'attachment {index}: {actual}, expected {details}')
                if embedded:
                    data, _, _ = mdf.extract_attachment(index=index)
                    if not isinstance(data, (bytes, bytearray)) or data.hex().upper() != wanted['data']:
                        problems.append(f'attachment {index} has different content')
    return problems


def check_written_files(directory: Path, *, stock_420: bool) -> int:
    """Count failed comparisons, including files that open but fail on channel access."""
    scenarios = set(STORAGE_420)
    if not stock_420:
        scenarios.update(path.stem for path in directory.glob('*.json'))

    failures = 0
    print(f'== Mdf4Net -> asammdf {asammdf_version}')
    for name in sorted(scenarios):
        mf4 = directory / f'{name}.mf4'
        expected = json.loads(mf4.with_suffix('.json').read_text())
        workaround = not stock_420 and asammdf_version == '8.8.35' and name in COLUMN_SCENARIOS
        # The mapped and stream readers parse LD links independently. A new pin
        # must pass both paths without the workaround, including the record control.
        modes = ('path', 'BytesIO') if name in STORAGE_420 and not workaround else ('path',)
        for mode in modes:
            try:
                problems = check_with_asammdf(mf4, expected, from_memory=mode == 'BytesIO', workaround=workaround)
            except Exception as error:
                # An open failure must not hide the other cases in the matrix.
                problems = [f'{type(error).__name__}: {error}']
            note = ', ListData workaround #81' if workaround else ''
            print(f"{'ok  ' if not problems else 'FAIL'}  {mf4.name} ({mode}{note})")
            for problem in problems[:10]:
                print(f'        {problem}')
            if problems:
                failures += 1
    return failures


def check_can(mdf: MDF, frames: list) -> list:
    names = ['ID', 'IDE', 'DLC', 'DataLength', 'BusChannel', 'Dir', 'EDL', 'BRS', 'DataBytes']
    try:
        signals = {name: mdf.get(f'CAN_DataFrame.{name}') for name in names}
    except Exception as error:
        return [f'CAN channels cannot be read ({error})']

    if len(signals['ID'].samples) != len(frames):
        return [f"{len(signals['ID'].samples)} CAN frames, expected {len(frames)}"]

    for index, frame in enumerate(frames):
        data = bytes.fromhex(frame['data'])
        actual = {
            't': float(signals['ID'].timestamps[index]),
            'id': int(signals['ID'].samples[index]) & 0x1FFFFFFF,
            'ext': bool(signals['IDE'].samples[index]),
            'fd': bool(signals['EDL'].samples[index]),
            'brs': bool(signals['BRS'].samples[index]),
            'bus': int(signals['BusChannel'].samples[index]),
            'tx': bool(signals['Dir'].samples[index]),
            'dlc': int(signals['DLC'].samples[index]),
            'data': as_python(signals['DataBytes'].samples[index])[:int(signals['DataLength'].samples[index])].hex().upper(),
        }
        wanted = {key: frame[key] for key in actual}
        wanted['data'] = data.hex().upper()
        if not math.isclose(actual['t'], wanted['t'], abs_tol=1e-12) or {k: v for k, v in actual.items() if k != 't'} != {k: v for k, v in wanted.items() if k != 't'}:
            return [f'CAN frame {index}: {actual}, expected {wanted}']
    return []


PDO_DBC = '''VERSION ""

NS_ :

BS_:

BU_: Node1

BO_ 385 TPDO1_Node1: 3 Node1
 SG_ Speed : 0|16@1+ (0.5,0) [0|32767.5] "rpm" Vector__XXX
 SG_ Counter : 16|8@1+ (1,0) [0|255] "" Vector__XXX

'''


def check_dbc_decoding(mdf: MDF, frames: list) -> list:
    """Decodes the PDO with a DBC through extract_bus_logging and compares the signals."""
    pdo = [f for f in frames if f['id'] == 0x181]
    speed = [int.from_bytes(bytes.fromhex(f['data'])[0:2], 'little') * 0.5 for f in pdo]
    counter = [bytes.fromhex(f['data'])[2] for f in pdo]
    with tempfile.TemporaryDirectory() as scratch:
        dbc = Path(scratch) / 'pdo.dbc'
        dbc.write_text(PDO_DBC)
        decoded = mdf.extract_bus_logging({'CAN': [(str(dbc), 0)]})
    found = {}
    for channel in decoded.iter_channels():
        if channel.name.endswith('Speed') or channel.name.endswith('Counter'):
            found[channel.name.rsplit('.', 1)[-1]] = channel
    problems = []
    for name, wanted in (('Speed', speed), ('Counter', counter)):
        signal = found.get(name)
        if signal is None:
            problems.append(f'DBC decoding produced no {name} signal')
        elif len(signal.samples) != len(wanted) or not np.allclose(signal.samples, wanted):
            problems.append(f'DBC-decoded {name}: {list(signal.samples[:5])}…, expected {wanted[:5]}…')
        elif not np.allclose(signal.timestamps, [f['t'] for f in pdo]):
            problems.append(f'DBC-decoded {name}: time stamps differ')
    return problems


# --- asammdf -> Mdf4Net --------------------------------------------------------------------------

def expectation(group: int, name: str, timestamps, values, unit=None) -> dict:
    def to_json(value):
        if isinstance(value, (bytes, bytearray)):
            return {'hex': bytes(value).hex()}
        if isinstance(value, str):
            return value
        if isinstance(value, (np.complexfloating, complex)):
            return {'complex': [to_json(value.real), to_json(value.imag)]}
        if math.isnan(value) or math.isinf(value):
            return {'float': repr(float(value)).replace('nan', 'NaN').replace('inf', 'Infinity')}
        return float(value)
    return {
        'group': group,
        'name': name,
        'unit': unit,
        'timestamps': [float(t) for t in timestamps],
        'values': [to_json(v) for v in values],
    }


def numeric_signals(count: int):
    t = np.arange(count, dtype=np.float64) * 0.002
    i = np.arange(count, dtype=np.int64)
    raw = {
        'a_u8': (i % 256).astype(np.uint8),
        'a_u16': ((i * 37) % 65536).astype(np.uint16),
        'a_u32': (i * 65537).astype(np.uint32),
        'a_u64': (i * 4294967297).astype(np.uint64),
        'a_i8': ((i % 256) - 128).astype(np.int8),
        'a_i16': (i * 11 - 16000).astype(np.int16),
        'a_i32': (i * -70001).astype(np.int32),
        'a_i64': (i * 1000000007 - 9000000000).astype(np.int64),
        'a_f32': (i * 0.5).astype(np.float32),
        'a_f64': np.sin(i * 0.01) * 1000,
    }
    signals = [Signal(samples=v, timestamps=t, name=k, unit='u' if k == 'a_f64' else '') for k, v in raw.items()]
    expected = [expectation(0, k, t, v.astype(np.float64), 'u' if k == 'a_f64' else None) for k, v in raw.items()]

    linear_raw = (i % 1000).astype(np.uint16)
    signals.append(Signal(samples=linear_raw, timestamps=t, name='a_linear', unit='km/h',
                          conversion={'a': 0.25, 'b': -10.0}))
    expected.append(expectation(0, 'a_linear', t, linear_raw * 0.25 - 10.0, 'km/h'))

    signals.append(Signal(samples=t, timestamps=t, name='a_formula', conversion={'formula': '2 * sin(X)'}))
    expected.append(expectation(0, 'a_formula', t, 2 * np.sin(t)))

    state_raw = (i % 4).astype(np.uint8)
    signals.append(Signal(samples=state_raw, timestamps=t, name='a_state', conversion={
        'val_0': 0, 'text_0': b'Off', 'val_1': 1, 'text_1': b'Idle', 'val_2': 2, 'text_2': b'Run'}))
    # No default text: a value without an entry reads as the raw value.
    expected.append(expectation(0, 'a_state', t, [['Off', 'Idle', 'Run'][int(v)] if v < 3 else int(v) for v in state_raw]))

    # Interpolated value table on a float channel with missing (NaN) samples: NaN stays NaN.
    table_raw = np.where(i % 10 == 0, np.nan, (i % 7) * 0.25)
    signals.append(Signal(samples=table_raw, timestamps=t, name='a_table_nan', conversion={
        'raw_0': 0.0, 'phys_0': 0.0, 'raw_1': 1.0, 'phys_1': 10.0, 'interpolation': True}))
    expected.append(expectation(0, 'a_table_nan', t, [v if math.isnan(v) else min(10.0, v * 10) for v in table_raw]))

    # A value-to-text table whose default is a nested range table: for an integer channel the
    # range [0, 1] includes 1 also when reached through the reference. The expected values follow
    # the format, not asammdf's own reading (8.8.27 reads range tables differently).
    nested_raw = np.array([0, 1, 2, 5])[i % 4].astype(np.uint8)
    signals.append(Signal(samples=nested_raw, timestamps=t, name='a_nested', conversion={
        'val_0': 5, 'text_0': 'five',
        'default_addr': {'lower_0': 0, 'upper_0': 1, 'phys_0': 10, 'default': 99}}))
    expected.append(expectation(0, 'a_nested', t, [{0: 10.0, 1: 10.0, 2: 99.0, 5: 'five'}[int(v)] for v in nested_raw]))
    return signals, expected


def write_asammdf_files(directory: Path, count: int = 2500) -> None:
    for compression in (0, 1, 2):
        signals, expected = numeric_signals(count)
        mdf = MDF(version='4.10')
        mdf.append(signals, comment='asammdf numeric')
        name = f'asammdf_numeric_c{compression}'
        mdf.save(directory / f'{name}.mf4', overwrite=True, compression=compression)
        mdf.close()
        (directory / f'{name}.json').write_text(json.dumps({'channels': expected}))

    signals, expected = numeric_signals(max(1, count // 5))
    mdf = MDF(version='4.20')
    mdf.append(signals)
    mdf.save(directory / 'asammdf_numeric_v420.mf4', overwrite=True)
    mdf.close()
    (directory / 'asammdf_numeric_v420.json').write_text(json.dumps({'channels': expected}))
    write_asammdf_column_file(directory)

    # Strings: fixed-length bytes and variable-length (VLSD) strings.
    count = 300
    t = np.arange(count, dtype=np.float64) * 0.01
    fixed = np.array([f'fix{n % 50}'.encode() for n in range(count)], dtype='S8')
    variable = [('var ' + 'y' * (n % 23) + f' {n}').encode('utf-8') for n in range(count)]
    # -14:00, the most negative time zone offset there is.
    strings_start = datetime(2026, 10, 20, 12, 0, 0, tzinfo=timezone(timedelta(hours=-14)))
    mdf = MDF(version='4.10')
    mdf.header.start_time = strings_start
    mdf.append([
        Signal(samples=fixed, timestamps=t, name='s_fixed', encoding='latin-1'),
        Signal(samples=np.array(variable), timestamps=t, name='s_variable', encoding='utf-8'),
    ])
    mdf.save(directory / 'asammdf_strings.mf4', overwrite=True, compression=2)
    mdf.close()
    (directory / 'asammdf_strings.json').write_text(json.dumps({'start': strings_start.isoformat(), 'channels': [
        expectation(0, 's_fixed', t, [v.decode() for v in fixed]),
        expectation(0, 's_variable', t, [v.decode() for v in variable]),
    ]}))

    # Several groups at different rates, starting in the year 2500 (beyond a signed 64-bit
    # nanosecond count, inside MDF's unsigned one), at +14:00, the largest time zone offset.
    start = datetime(2500, 1, 2, 3, 4, 5, tzinfo=timezone(timedelta(hours=14)))
    mdf = MDF(version='4.10')
    mdf.header.start_time = start
    t_fast = np.arange(1000) * 0.001
    t_slow = np.arange(20) * 0.05
    mdf.append([Signal(samples=np.arange(1000, dtype=np.float64) * 0.1, timestamps=t_fast, name='m_fast')])
    mdf.append([Signal(samples=np.arange(20, dtype=np.int32) * -3, timestamps=t_slow, name='m_slow')])
    mdf.save(directory / 'asammdf_multigroup.mf4', overwrite=True)
    mdf.close()
    (directory / 'asammdf_multigroup.json').write_text(json.dumps({'start': start.isoformat(), 'channels': [
        expectation(0, 'm_fast', t_fast, np.arange(1000) * 0.1),
        expectation(1, 'm_slow', t_slow, np.arange(20) * -3.0),
    ]}))

    write_virtual_group(directory, cycles=4)
    write_remote_master_group(directory)
    mdf = MDF(version='4.10')
    mdf.append([Signal(samples=np.array([1], dtype=np.uint8), timestamps=np.array([0.0]), name='status')])
    event = EventBlock(event_type=5, cause=3, sync_base=1500, sync_factor=0.001)
    event.name = 'Script trigger'
    event.comment = '<EVcomment><TX>threshold</TX></EVcomment>'
    mdf.events.append(event)
    mdf.save(directory / 'asammdf_events.mf4', overwrite=True)
    mdf.close()
    (directory / 'asammdf_events.json').write_text(json.dumps({'events': [
        {'type': 5, 'time': 1.5, 'range': 0, 'cause': 3, 'name': 'Script trigger', 'comment': 'threshold'},
    ]}))
    mdf = MDF(version='4.10')
    contents = b'from asammdf\n' * 40
    mdf.attach(contents, file_name='notes.txt', mime='text/plain', comment='Notes', compression=True)
    mdf.attach(b'external', file_name='settings.ini', mime='text/plain', comment='External reference', embedded=False)
    mdf.save(directory / 'asammdf_attachments.mf4', overwrite=True)
    mdf.close()
    (directory / 'asammdf_attachments.json').write_text(json.dumps({'attachments': [
        {'name': 'notes.txt', 'mime': 'text/plain', 'comment': 'Notes', 'data': contents.hex()},
        {'name': 'settings.ini', 'mime': 'text/plain', 'comment': 'External reference', 'data': None},
    ]}))


def write_asammdf_column_file(directory: Path) -> None:
    timestamps = np.arange(400, dtype=np.float64) * 0.125
    values = np.arange(400, dtype=np.uint16) * 3
    signal = Signal(samples=values, timestamps=timestamps, name='column_speed')
    # asammdf 8.8.34 exposes column storage through its internal writer. That path expects
    # these optional structure attributes even on a scalar signal.
    signal.axes = {}
    signal.conversions = {}
    signal.units = {}
    name = 'asammdf_column_v420'
    with MDF(version='4.20') as mdf:
        mdf._mdf._column_storage = True
        mdf.append([signal])
        mdf.save(directory / f'{name}.mf4', overwrite=True, compression=2)

    expected = expectation(1, signal.name, timestamps, values)
    (directory / f'{name}.json').write_text(json.dumps({'channels': [expected]}))


def write_asammdf_can_fd_file(directory: Path) -> None:
    # DataLength stores a DLC. The conversion table gives the number of bytes to keep.
    lengths = [0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 20, 24, 32, 48, 64]
    table = {f'raw_{i}': i for i in range(len(lengths))}
    table.update({f'phys_{i}': n for i, n in enumerate(lengths)})
    conversion = ChannelConversion(conversion_type=v4c.CONVERSION_TYPE_TAB, val_param_nr=2 * len(lengths), **table)
    size = np.dtype('u1', metadata={'conversion': conversion})
    samples = np.zeros(len(lengths), dtype=[
        ('CAN_DataFrame.ID', '<u4'), ('CAN_DataFrame.DLC', 'u1'), ('CAN_DataFrame.DataLength', size),
        ('CAN_DataFrame.EDL', 'u1'), ('CAN_DataFrame.BusChannel', 'u1'), ('CAN_DataFrame.DataBytes', 'u1', (64,)),
    ])
    timestamps = np.arange(len(lengths), dtype=np.float64) * 0.125
    frames = []
    for dlc, length in enumerate(lengths):
        data = np.arange(dlc, dlc + 64, dtype=np.uint8)
        samples[dlc] = (0x123, dlc, dlc, 1, 1, data)
        frames.append({'t': float(timestamps[dlc]), 'id': 0x123, 'ext': False, 'fd': True, 'bus': 1,
                       'data': data[:length].tobytes().hex()})
    source = Source('CAN1', 'CAN1', '', Source.SOURCE_BUS, Source.BUS_TYPE_CAN)
    path = directory / 'asammdf_can_fd.mf4'
    with MDF(version='4.10') as mdf:
        mdf.append([Signal(samples=samples, timestamps=timestamps, name='CAN_DataFrame', source=source)])
        mdf.save(path, overwrite=True)
    with MDF(path) as mdf:
        np.testing.assert_array_equal(mdf.get('CAN_DataFrame.DataLength', raw=True).samples, np.arange(len(lengths)))
        np.testing.assert_array_equal(mdf.get('CAN_DataFrame.DataLength').samples, lengths)
    path.with_suffix('.json').write_text(json.dumps({'can': frames}))


def write_asammdf_complex_file(directory: Path) -> None:
    indices = np.arange(100, dtype=np.float64)
    timestamps = indices * 0.125
    signals, expected = [], []
    for i, dtype in enumerate(('<c8', '>c8', '<c16', '>c16')):
        name = f'a_complex_{i}'
        samples = (indices * 0.5 + i - (indices + i) * 0.25j).astype(dtype)
        signals.append(Signal(samples=samples, timestamps=timestamps, name=name))
        expected.append(expectation(0, name, timestamps, samples))

    with MDF(version='4.20') as mdf:
        mdf.append(signals)
        mdf.save(directory / 'asammdf_complex_v420.mf4', overwrite=True)
    (directory / 'asammdf_complex_v420.json').write_text(json.dumps({'channels': expected}))


def write_asammdf_bitfield_file(directory: Path) -> None:
    high_mask = 1 << 63
    high = ChannelConversion(conversion_type=7, val_param_nr=2, ref_param_nr=3,
                             val_0=0, val_1=high_mask, text_0=b'off', text_1=b'on', default_addr=b'unknown')
    high.name = 'high'
    low = ChannelConversion(conversion_type=7, val_param_nr=2, ref_param_nr=3,
                            val_0=0, val_1=1, text_0=b'no', text_1=b'yes', default_addr=b'unknown')
    low.name = 'low'
    conversion = ChannelConversion(conversion_type=11, val_param_nr=2, ref_param_nr=2,
                                   mask_0=high_mask, mask_1=1, text_0=high, text_1=low)
    values = np.array([0, high_mask, high_mask | 1, 1], dtype=np.uint64)
    timestamps = np.arange(len(values), dtype=np.float64)
    signed = np.array([-1, 0, 1, -128], dtype=np.int8)
    signed_labels = ['', 'high=off|low=no', 'high=off|low=yes', '']
    if conversion.convert(signed).tolist() != [label.encode() for label in signed_labels]:
        raise AssertionError('The reference conversion differs for signed bitfield samples')
    wide = np.array([high_mask - 1, high_mask, high_mask + 1, (1 << 64) - 1], dtype=np.uint64)
    wide_conversion = ChannelConversion(conversion_type=11, val_param_nr=1, ref_param_nr=1,
                                        mask_0=(1 << 64) - 1, text_0=high)
    wide_labels = ['high=unknown', 'high=on', 'high=unknown', 'high=unknown']
    if wide_conversion.convert(wide).tolist() != [label.encode() for label in wide_labels]:
        raise AssertionError('The reference conversion differs for adjacent UInt64 samples')
    with MDF(version='4.20') as mdf:
        mdf.append([Signal(samples=values, timestamps=timestamps, name='status', conversion=conversion),
                    Signal(samples=signed, timestamps=timestamps, name='signed_status', conversion=conversion),
                    Signal(samples=wide, timestamps=timestamps, name='wide_status', conversion=wide_conversion)])
        mdf.save(directory / 'asammdf_bitfield_v420.mf4', overwrite=True)
    expected = expectation(0, 'status', timestamps, ['high=off|low=no', 'high=on|low=no', 'high=on|low=yes', 'high=off|low=yes'])
    signed_expected = expectation(0, 'signed_status', timestamps, signed_labels)
    wide_expected = expectation(0, 'wide_status', timestamps, wide_labels)
    (directory / 'asammdf_bitfield_v420.json').write_text(json.dumps({'channels': [expected, signed_expected, wide_expected]}))


class RawBlocks:
    """Lays out an MDF file block by block, for constructs no writer in reach produces. Blocks
    are named; a link is the name of another block or 0."""

    def __init__(self):
        self.blocks = []  # (name, block id, links, data)

    def block(self, name, block_id, links, data):
        self.blocks.append((name, block_id, links, data))

    def text(self, name, value):
        raw = value.encode() + b'\0'
        self.block(name, b'##TX', [], raw + b'\0' * (-len(raw) % 8))

    def linear(self, name, factor, offset):
        # cc_type, precision, flags, ref count, value count, physical range, then b and a.
        self.block(name, b'##CC', [0, 0, 0, 0], struct.pack('<BBHHHdddd', 1, 0, 0, 0, 2, 0, 0, offset, factor))

    def channel(self, name, next_channel, label, channel_type, sync_type, conversion, byte_offset=0, bit_count=0):
        # cn_type, sync type, data type (unsigned LE), bit offset, byte offset, bit count, flags,
        # invalidation bit, precision, reserved, attachment count, then six range doubles.
        data = struct.pack('<BBBBIIIIBBH', channel_type, sync_type, 0, 0, byte_offset, bit_count, 0, 0, 0, 0, 0) + bytes(48)
        self.block(name, b'##CN', [next_channel, 0, label, 0, conversion, 0, 0, 0], data)

    def channel_group(self, name, first_channel, cycles, data_bytes, flags=0, master_group=None):
        # record id, cycle count, flags, path separator, reserved, data bytes, invalidation bytes.
        # With the remote master flag (bit 3) the block carries the seventh link, cg_cg_master.
        links = [0, first_channel, 0, 0, 0, 0] + ([master_group] if master_group else [])
        self.block(name, b'##CG', links, struct.pack('<QQHHIII', 0, cycles, flags, 0, 0, data_bytes, 0))

    def write(self, path: Path, version: str) -> None:
        """Writes the blocks in order, each starting at a multiple of 8 bytes."""
        offsets, position = {}, 64
        for name, _, links, data in self.blocks:
            offsets[name] = position
            position += 24 + 8 * len(links) + len(data)
            position += -position % 8
        number = int(version.replace('.', ''))
        out = bytearray(b'MDF     ' + version.ljust(8).encode() + b'rawbytes' + bytes(4) + struct.pack('<H', number) + bytes(34))
        for _, block_id, links, data in self.blocks:
            out += block_id + bytes(4) + struct.pack('<QQ', 24 + 8 * len(links) + len(data), len(links))
            out += struct.pack(f'<{len(links)}Q', *[offsets[link] if link else 0 for link in links]) + data
            out += bytes(-len(out) % 8)
        path.write_bytes(bytes(out))


def write_virtual_group(directory: Path, cycles: int) -> None:
    """A finalized file whose only channel group stores no record bytes: a virtual time master
    (index * 0.5 s) and a virtual data channel (index * 2 + 1). The cycle count alone gives the
    number of samples. Neither writer produces such a group through its public API, so the blocks
    are laid out here by hand; asammdf's reading of the master is the cross-check."""
    raw = RawBlocks()
    raw.block('hd', b'##HD', ['dg', 0, 0, 0, 0, 0], bytes(32))
    raw.block('dg', b'##DG', [0, 'cg', 0, 0], bytes(8))
    raw.channel_group('cg', 'cn_time', cycles, 0)
    raw.channel('cn_time', 'cn_index', 'tx_time', 3, 1, 'cc_time')  # virtual master, time
    raw.channel('cn_index', 0, 'tx_index', 6, 0, 'cc_index')  # virtual data
    raw.text('tx_time', 'v_time')
    raw.text('tx_index', 'v_index')
    raw.linear('cc_time', 0.5, 0.0)
    raw.linear('cc_index', 2.0, 1.0)
    mf4 = directory / 'raw_virtual_group.mf4'
    raw.write(mf4, '4.10')

    index = np.arange(cycles, dtype=np.float64)
    mdf = MDF(str(mf4))
    try:
        # asammdf 8.8.27 reads the master of such a group, but not its channels (it divides by the
        # record size); the channel values follow the format.
        master = mdf.get_master(0)
    finally:
        mdf.close()
    if list(master) != list(index * 0.5):
        raise SystemExit(f'asammdf reads the virtual master as {list(master)}, expected {list(index * 0.5)}')
    (directory / 'raw_virtual_group.json').write_text(json.dumps({'channels': [
        expectation(0, 'v_time', index * 0.5, index * 0.5),
        expectation(0, 'v_index', index * 0.5, index * 2 + 1),
    ]}))


def write_remote_master_group(directory: Path) -> None:
    """An MDF 4.20 file whose second channel group takes its master from the first (cg_flags bit
    3, cg_cg_master): the master group holds the time (raw 2, 3, 4 at 0.25 s: 0.5, 0.75, 1.0 s),
    the remote group holds r_value (10, 20, 30) and no master channel of its own, and a third
    group (r_chain: 1, 2, 3) refers to the second, so its master is two links away. asammdf
    reads such groups but writes them only with column-oriented storage, so the file is laid out
    by hand; asammdf's reading of the two remote groups' master is the cross-check."""
    raw = RawBlocks()
    raw.block('hd', b'##HD', ['dg_master', 0, 0, 0, 0, 0], bytes(32))
    raw.block('dg_master', b'##DG', ['dg_remote', 'cg_master', 'dt_master', 0], bytes(8))
    raw.channel_group('cg_master', 'cn_time', 3, 1)
    raw.channel('cn_time', 0, 'tx_time', 2, 1, 'cc_time', bit_count=8)  # master, time
    raw.text('tx_time', 'r_time')
    raw.linear('cc_time', 0.25, 0.0)
    raw.block('dt_master', b'##DT', [], bytes([2, 3, 4]))
    raw.block('dg_remote', b'##DG', ['dg_chain', 'cg_remote', 'dt_remote', 0], bytes(8))
    raw.channel_group('cg_remote', 'cn_value', 3, 1, flags=1 << 3, master_group='cg_master')
    raw.channel('cn_value', 0, 'tx_value', 0, 0, 0, bit_count=8)  # fixed-length, no conversion
    raw.text('tx_value', 'r_value')
    raw.block('dt_remote', b'##DT', [], bytes([10, 20, 30]))
    raw.block('dg_chain', b'##DG', [0, 'cg_chain', 'dt_chain', 0], bytes(8))
    raw.channel_group('cg_chain', 'cn_chain', 3, 1, flags=1 << 3, master_group='cg_remote')
    raw.channel('cn_chain', 0, 'tx_chain', 0, 0, 0, bit_count=8)
    raw.text('tx_chain', 'r_chain')
    raw.block('dt_chain', b'##DT', [], bytes([1, 2, 3]))
    mf4 = directory / 'raw_remote_master.mf4'
    raw.write(mf4, '4.20')

    timestamps = [0.5, 0.75, 1.0]
    wanted = {'r_value': [10, 20, 30], 'r_chain': [1, 2, 3]}
    mdf = MDF(str(mf4))
    try:
        for group, name in ((1, 'r_value'), (2, 'r_chain')):
            master = list(mdf.get_master(group))
            signal = mdf.get(name, group=group)
            read = (master, list(signal.timestamps), list(signal.samples))
            if read != (timestamps, timestamps, wanted[name]):
                raise SystemExit(f'asammdf reads remote master group {group} as {read}, expected {(timestamps, timestamps, wanted[name])}')
    finally:
        mdf.close()
    (directory / 'raw_remote_master.json').write_text(json.dumps({'channels': [
        expectation(0, 'r_time', timestamps, timestamps),
        expectation(1, 'r_value', timestamps, wanted['r_value']),
        expectation(2, 'r_chain', timestamps, wanted['r_chain']),
    ]}))


def check_metadata(path: Path, schemas: Path | None) -> None:
    """Check all MD blocks as stored. Supply the external MDF comment schemas for XSD validation."""
    content = path.read_bytes()
    offset = 64
    seen = set()
    while offset < len(content):
        tag, length, links = struct.unpack_from('<4s4xQQ', content, offset)
        if length < 24 or offset + length > len(content):
            raise AssertionError('Invalid block length')
        if tag == b'##MD':
            xml = content[offset + 24 + links * 8:offset + length].rstrip(bytes(1))
            element = ET.fromstring(xml)
            kind = element.tag.rsplit('}', 1)[-1][:2].lower()
            seen.add(kind)
            if schemas is not None:
                subprocess.run(['xmllint', '--nonet', '--noout', '--schema', str(schemas / f'{kind}_comment.xsd'), '-'],
                               input=xml, check=True)
        offset = (offset + length + 7) & ~7
    if seen != {'hd', 'fh', 'cg', 'cn', 'cc', 'si', 'ev', 'at'}:
        raise AssertionError(f'Unexpected metadata blocks: {seen}')


def check_interleaved(path: Path, first: bytes) -> None:
    """Require both original VLSD samples from mdfr and Mdf4Net, even when asammdf loses one."""
    timestamps = [1.0, 2.0]
    payloads = [first, bytes([9, 8])]
    path.with_suffix('.json').write_text(json.dumps({'channels': [
        expectation(0, 'payload', timestamps, payloads),
        expectation(1, 'speed', [1.25], [300]),
    ]}))

    reference = Mdfr(str(path))
    reference.load_all_channels_data_in_memory()
    np.testing.assert_array_equal(reference.get_channel_master_data('payload'), timestamps)
    # Compare byte strings directly so even an extra trailing zero fails the check.
    actual = reference.get_channel_data('payload')
    if actual != payloads:
        raise AssertionError(f'{path.name}: mdfr read {actual!r}, expected {payloads!r}')
    np.testing.assert_array_equal(reference.get_channel_master_data('speed'), [1.25])
    np.testing.assert_array_equal(reference.get_channel_data('speed'), [300])
    print(f'ok    {path.name} (mdfr, exact payload lengths and bytes)')

    with MDF(path) as mdf:
        # Keep the separate VLSD group and interleaved record IDs in both fixtures.
        assert len({g.data_group.address for g in mdf.groups}) == 1
        assert mdf.groups[0].data_group.record_id_len == 4
        vlsd, = (g.channel_group for g in mdf.groups if g.channel_group.flags & v4c.FLAG_CG_VLSD)
        np.testing.assert_equal((vlsd.cycles_nr, vlsd.samples_byte_nr, vlsd.invalidation_bytes_nr),
                                (2, sum(map(len, payloads)), 0))
        speed = mdf.get('speed')
        np.testing.assert_array_equal(speed.timestamps, [1.25])
        np.testing.assert_array_equal(speed.samples, [300])
        payload = mdf.get('payload')
        # Only the documented one-sample result is allowed for the affected readers.
        if (path.name == 'interleaved-short.mf4' and asammdf_version in ('8.8.27', '8.8.35')
                and len(payload.samples) == 1):
            np.testing.assert_array_equal(payload.timestamps, [1.0])
            np.testing.assert_array_equal(payload.samples, [list(first)])
            print(f'KNOWN  {path.name}: asammdf {asammdf_version} omits the sample at 2 s (#77)')
        else:
            np.testing.assert_array_equal(payload.timestamps, timestamps)
            padded = [list(data.ljust(len(first), b'\0')) for data in payloads]
            np.testing.assert_array_equal(payload.samples, padded)


def check_extended(configuration: str, directory: Path, schemas: Path | None) -> None:
    """Check the layouts that need structured arrays or block links in addition to scalar samples."""
    if run_probe(configuration, 'write-extended', directory):
        raise AssertionError('Writing the extended scenarios failed')
    check_metadata(directory / 'metadata.mf4', schemas)
    with MDF(directory / 'metadata.mf4') as mdf:
        np.testing.assert_array_equal(mdf.get('pressure').samples, [42])
    with MDF(directory / 'matrix.mf4') as mdf:
        table = mdf.get('table').samples
        np.testing.assert_array_equal(table['table'][0], [[1, 2, 3], [4, 5, 6]])
        np.testing.assert_array_equal(table[0][1], [10, 20])
        np.testing.assert_array_equal(table[0][2], [100, 200, 300])
        # asammdf exposes the HD link, but does not expand the CH tree.
        link = mdf.header.channel_tree_addr
        with (directory / 'matrix.mf4').open('rb') as stream:
            stream.seek(link)
            header = stream.read(88)
            # One direct channel reference requires a GROUP (0), not a FUNCTION (1).
            assert header[:4] == b'##CH' and struct.unpack_from('<IB', header, 80) == (1, 0)
            for address, tag in zip(struct.unpack_from('<3Q', header, 56), (b'##DG', b'##CG', b'##CN')):
                stream.seek(address)
                assert stream.read(4) == tag
        assert mdf.header.author == 'interop'
    with MDF(directory / 'bus-events.mf4') as mdf:
        np.testing.assert_array_equal(mdf.get('CAN_RemoteFrame.ID').samples, [0x321])
        np.testing.assert_array_equal(mdf.get('CAN_RemoteFrame.DLC').samples, [6])
        np.testing.assert_array_equal(mdf.get('LIN_Frame.ID').samples, [33])
        np.testing.assert_array_equal(mdf.get('LIN_Frame.DataBytes').samples[0][:3], [11, 12, 13])
        np.testing.assert_array_equal(mdf.get('ETH_Frame.EtherType').samples, [0x800])
    check_interleaved(directory / 'interleaved.mf4', bytes(range(5, 17)))
    check_interleaved(directory / 'interleaved-short.mf4', bytes([5, 6, 7]))
    if run_probe(configuration, 'verify', directory):
        raise AssertionError('Mdf4Net could not verify the interleaved groups')
    with MDF(directory / 'calendar.mf4') as mdf:
        assert int(mdf.get('date').samples['ms'][0]) == 14000
        assert int(mdf.get('clock').samples['ms'][0]) == 43994000
        np.testing.assert_array_equal(mdf.get('message').samples[0][:2], [8, 2])
    with MDF(directory / 'overview.mf4') as mdf:
        np.testing.assert_array_equal(mdf.get('signal').samples, [2, 6])
        # The library exposes the link but does not expand the reduction records.
        sr = mdf.groups[0].channel_group.first_sample_reduction_addr
        with (directory / 'overview.mf4').open('rb') as stream:
            stream.seek(sr)
            level = stream.read(64)
            assert level[:4] == b'##SR'
            dl, cycles, interval, sync = struct.unpack_from('<QQdB', level, 32)
            assert (cycles, interval, sync) == (1, 1.0, 1)
            stream.seek(dl)
            links = stream.read(40)
            assert links[:4] == b'##DL'
            stream.seek(struct.unpack_from('<Q', links, 32)[0])
            assert stream.read(24)[:4] == b'##RD'
            np.testing.assert_array_equal(struct.unpack('<6d', stream.read(48)), [0, 4, 0.5, 2, 0.5, 6])
    values = np.zeros(1, dtype=[('table', '<u2', (2, 3))])
    values['table'][0] = np.arange(1, 7).reshape(2, 3)
    with MDF(version='4.10') as mdf:
        mdf.append([Signal(samples=values, timestamps=np.array([1.0]), name='table')])
        mdf.save(directory / 'reference-matrix.mf4', overwrite=True)
    if run_probe(configuration, 'verify-extended', directory):
        raise AssertionError('Reading the asammdf channel array failed')
    print('ok   extended layouts and reference matrix')


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument('--configuration', default='Release')
    parser.add_argument('--keep', type=Path, help='write the files here instead of a temporary directory')
    options = parser.add_mutually_exclusive_group()
    options.add_argument('--stock-420', action='store_true',
                         help='only check MDF 4.20 column and record storage via path and BytesIO, without workarounds')
    options.add_argument('--schemas', type=Path, help='validate MD blocks with xmllint and local *_comment.xsd files')
    args = parser.parse_args()

    with tempfile.TemporaryDirectory() as scratch:
        root = args.keep or Path(scratch)
        ours, theirs = root / 'mdf4net', root / 'asammdf'
        ours.mkdir(parents=True, exist_ok=True)

        if run_probe(args.configuration, 'write', ours) != 0:
            print('FAIL  the probe could not write its files')
            return 1
        failed = check_written_files(ours, stock_420=args.stock_420) != 0
        if args.stock_420:
            return int(failed)

        extended = root / 'extended'
        extended.mkdir(parents=True, exist_ok=True)
        check_extended(args.configuration, extended, args.schemas)

        # Also exercise the probe's numeric window on the invalid samples in columns_v420_*.
        print('\n== Mdf4Net reads the scenarios checked by asammdf')
        failed |= run_probe(args.configuration, 'verify', ours) != 0

        print('\n== asammdf -> Mdf4Net')
        theirs.mkdir(parents=True, exist_ok=True)
        write_asammdf_files(theirs)
        write_asammdf_can_fd_file(theirs)
        write_asammdf_complex_file(theirs)
        write_asammdf_bitfield_file(theirs)
        failed |= run_probe(args.configuration, 'verify', theirs) != 0

        return 1 if failed else 0


if __name__ == '__main__':
    sys.exit(main())
