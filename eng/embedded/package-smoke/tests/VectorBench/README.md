# Console vector benchmark

Use the [package smoke prerequisites](../../README.md#build) with the packages. Set ILC and SDK for a build of your own. Run from the repository root.

```bash
rid=nds  # nds, 3ds, gamecube, wii, wiiu, psp, vita
ISA_STRICT=ON bash eng/embedded/package-smoke/publish.sh $rid <packages> VectorBench
```

Run the image and capture the host's `PackageSmoke` reports. Stage 200 reports a bit mask for Vector, Vector128 and Vector64 acceleration (1, 2 and 4). Explicit vector operations can still be lowered when a general acceleration flag is false.

Stages 201–214 report elapsed microseconds in hexadecimal for 64 calls, taking the fastest of three samples after a warmup. Each call processes 1024 bytes or 256 floats. Compare the same stage on the same target with identical emulator settings. Emulated times can vary with host load and do not predict hardware frame rates.

| Stage | Operation |
| --- | --- |
| 201–204 | Byte search, sequence equality, copy, rotate hash |
| 205–208 | Motion update, absolute value and division, dot product, broadcast multiply |
| 209–212 | Shuffle, multiply-add estimate, matrix transform, quaternion rotation |
| 213–214 | Vector64 addition, conditional selection |

For recompiling emulators such as Cemu, add `-p:DefineConstants=VECTOR_BENCH_WARMUP` to the publish command for four extra untimed passes of 512 calls per operation. Use the same setting on both builds. Repeat launches and compare medians. A warmup checksum failure returns 600 plus the operation index.

Success returns 100. A lane mismatch returns 300 plus the zero-based operation index. A repeated checksum mismatch returns 400 plus the index. Overlapping pair division and out-of-range shuffle failures return 501 and 502 respectively. Code 503 checks word order, invalid selectors, signed zero and NaN payloads. Code 504 checks byte equality for all combinations of offsets modulo four and a mismatch at each position. Code 505 checks copies across size thresholds, including unaligned, overlapping and identical spans.
