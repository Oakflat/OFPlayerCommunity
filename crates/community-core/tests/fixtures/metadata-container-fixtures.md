These two tiny files contain only generated 440 Hz sine audio. They were made for
the CAF/MKA metadata fallback tests, with no third-party recording or artwork.

Generation used local FFmpeg 8.1.1; FFmpeg is not required to run the tests:

```text
ffmpeg -f lavfi -i sine=frequency=440:duration=0.04 -ac 2 -ar 44100 -c:a pcm_s16le -metadata title="Synthetic CAF" -metadata artist="Offline Probe" -metadata album="Format Test" metadata-container-tagged.caf
ffmpeg -f lavfi -i sine=frequency=440:duration=0.04 -ac 2 -ar 44100 -c:a flac -metadata title="Synthetic MKA" -metadata artist="Offline Probe" -metadata album="Format Test" -attach synthetic-cover.png -metadata:s:t mimetype=image/png metadata-container-tagged.mka
```

`metadata-container-cover.png` was a generated 2×1 solid-color PNG. It is
embedded in the MKA fixture and kept separately so the test can compare the
decoded artwork bytes exactly.
