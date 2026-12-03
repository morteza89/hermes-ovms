import io
import os
import stat
import wave
from pathlib import Path
from typing import Protocol


MAX_AUDIO = 8 * 1024 * 1024


class Rejected(Exception):
    pass


class Converter(Protocol):
    def to_pcm_wav(self, data: bytes, suffix: str) -> bytes: ...


def checked_wav(data):
    if not isinstance(data, bytes) or not 44 <= len(data) <= MAX_AUDIO:
        raise Rejected('Invalid WAV audio.')
    try:
        if int.from_bytes(data[4:8], 'little') != len(data) - 8:
            raise ValueError
        with wave.open(io.BytesIO(data)) as source:
            count = source.getnframes()
            width = source.getsampwidth() * source.getnchannels()
            if not (count and source.getframerate() and count * width <= len(data)
                    and len(source.readframes(count)) == count * width):
                raise ValueError
    except Exception:
        raise Rejected('Invalid WAV audio.') from None
    return 'audio.wav', 'audio/wav', data


def checked_mp3(data):
    start, end = 0, len(data)
    if data.startswith(b'ID3'):
        if end < 10 or data[3] not in (2, 3, 4) or any(byte >= 128 for byte in data[6:10]):
            raise Rejected('Invalid MP3 tag.')
        size = 0
        for byte in data[6:10]:
            size = size * 128 + byte
        start = 10 + size + (10 if data[3] == 4 and data[5] & 16 else 0)
    if data[-128:-125] == b'TAG':
        end -= 128
    frames = 0
    while start + 4 <= end:
        sync, flags, rate, _ = data[start:start + 4]
        version = (flags >> 3) & 3
        index, frequency = rate >> 4, (rate >> 2) & 3
        if (sync != 255 or flags & 224 != 224 or version == 1 or flags & 6 != 2
                or index in (0, 15) or frequency == 3):
            break
        rates = ((32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320)
                 if version == 3 else (8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160))
        sample_rate = (44100, 48000, 32000)[frequency] // {3: 1, 2: 2, 0: 4}[version]
        start += (144000 if version == 3 else 72000) * rates[index - 1] // sample_rate + ((rate >> 1) & 1)
        frames += 1
    if not frames or start != end:
        raise Rejected('Invalid MP3 audio.')
    return 'audio.mp3', 'audio/mpeg', data


def prepare(file_path, converter: Converter | None):
    path = Path(file_path)
    if os.name == 'nt' and (str(path.absolute()).startswith('\\\\') or path.is_reserved()
                            or ':' in str(path)[len(path.drive):]):
        raise Rejected('Local recording file required.')
    try:
        if not stat.S_ISREG(path.stat().st_mode):
            raise OSError
        with path.open('rb') as source:
            info = os.fstat(source.fileno())
            if not stat.S_ISREG(info.st_mode) or not 0 < info.st_size <= MAX_AUDIO:
                raise Rejected('Empty or oversized audio.')
            data = source.read(MAX_AUDIO + 1)
            if len(data) != info.st_size:
                raise Rejected('Audio size changed.')
    except OSError:
        raise Rejected('Cannot read audio file.') from None
    suffix = path.suffix.lower()
    if suffix == '.wav':
        return checked_wav(data)
    if suffix == '.mp3':
        return checked_mp3(data)
    if converter is None:
        raise Rejected('Audio conversion unavailable.')
    try:
        return checked_wav(converter.to_pcm_wav(data, suffix))
    except Exception:
        raise Rejected('Audio conversion failed.') from None