# Fixtures

Samples the native engine is checked against, one folder per sample:

```
fixtures/<name>/input.lua     the protected script (must be one you may keep in
                              the repository: a sample you own, or one that is
                              already part of the project's history)
fixtures/<name>/notes.md      optional: version, what the script does, what is
                              expected to stay unrecovered
```

The protected script is its own expectation: `tools/verify_native.py` runs the
*original* in the same sandbox as the output and compares what both do, so
nothing else has to be recorded by hand. Add one and CI picks it up
(`.github/workflows/native.yml` runs every `fixtures/*/input.lua`).

Run one by hand:

```sh
cd engines/luraph
python tools/verify_native.py engine \
  --binary native/target/release/luraph-deob \
  --input fixtures/<name>/input.lua --expect fixtures/<name>/input.lua \
  --out /tmp/<name>.deobf.luau --json /tmp/<name>.json
```

`fixtures/selftest/plain.lua` is not obfuscated: it exists so the sandbox
harness itself is exercised (in CI and by hand) without a protected sample.
