# luraph-deob (native)

The Rust deobfuscator for Luraph-protected Luau. It reads the script, runs it
once in a sandbox to capture what it does, lifts the VM's functions back to
plain Luau, and writes the result out.

```
native/          this crate
../runtime/      the capture sandbox (envlog.luau and the fake Roblox API)
../bin/<os>-<arch>/  the bundled Luau runtime it runs everything with
../tools/        verify_native.py (behaviour checks), build_luau.py (runtime)
```

## Build

```sh
cd engines/luraph/native
cargo build --release          # target/release/luraph-deob
cargo test                     # unit tests live in #[cfg(test)] in src/*.rs
```

`rust-toolchain.toml` pins Rust 1.88 (edition 2024 and let chains need it). The
Luau binaries in `../bin/` must be present and executable; if they are missing,
`python ../tools/build_luau.py` installs them.

The engine finds the project folder (the one holding `runtime/` and `bin/`) by
walking up from its own path and from the working directory, so a copy of the
release binary next to a `bin/` folder works with no setup. `DEOB_ROOT`
overrides that.

## Check that an output works

A completeness report is not a result: an output can parse, be reported
complete, and still fail on its first line that runs. `../tools/verify_native.py`
closes that gap by running the output in the same sandbox the capture uses and
comparing what it does with what the original protected script does:

```sh
# deobfuscate, then check the output against the original's behaviour
python ../tools/verify_native.py engine \
  --binary target/release/luraph-deob \
  --input ../fixtures/<name>/input.lua \
  --expect ../fixtures/<name>/input.lua     # the protected script is its own
                                            # expectation: both are run
# or check a file that was already produced
python ../tools/verify_native.py output out.luau --expect original.lua
```

It fails when the output does not parse, when it raises where the original did
not, when the effects of the two runs barely overlap, when the engine reports
fewer stubs/constants than the output actually contains, or (with
`--strict-globals`) when the output reads a global that neither it nor the
Roblox environment defines.

## What the report means

`Functions Recovered: n/m` counts lifted functions; the lines under it name
everything that is missing, and each is either visible in the output or
counted:

| Line | In the output | Meaning |
| --- | --- | --- |
| `Functions Not Lifted` | `error("devirt: could not lift closure: …")` | the function's body could not be recovered at all |
| `Functions With Missing Code` | `error("devirt: …")` per block | some blocks of a lifted function were not recovered |
| `Constants Not Decoded` | `nil --[[ constant not decoded ]]` | a constant the capture never saw decoded |
| `Values Not Recovered` | `nil --[[ the caller's registers ]]`, `nil --[[ read through an unresolved table ]]`, `nil --[[ part of an upvalue ]]` | a value the lift gave up on; code using it will not do what the script does |
| `Luraph Runtime Functions Not Lifted` | `local function luraph_runtimeN(...) error(...)` | helpers of the VM itself (e.g. `LPH_ENCFUNC`), not part of the script |
| `Blocks Marked Not Lifted In Output` | `error("devirt: …")` | counted from the output, not predicted |

An output with any of these is reported as *partially* deobfuscated; the verdict
is never `Complete` while one of them is present. `DEOB_MIN_COMPLETE` (default
80) decides only whether an output that is below that share is withheld
entirely.

## The pipeline

`main.rs` → `detect.rs` (engine and format) → `unformat.rs` (undo formatter and
anti-format line tricks) → `capture.rs` (run the script in the sandbox,
instrumented by `instrument.rs`) → `driver.rs` (chunk discovery, anti-tamper
retries, lift, output) → `lift.rs`/`rounds.rs` (successive lifts, each able to
ask for more constants) → `devirt/` (symbolic walk of the VM's handlers) →
`lower/` (IR → CFG → structured Luau).

Version support: `detect.rs` recognises `v14.0`–`v14.9` (Retmeta loaders),
`v15.0`–`v15.2` (Setmeta loaders) and wrapper-only scripts. v14 and v15 lift
through the same walk; the version-specific parts are the call conventions in
`devirt/calls.rs` and `devirt/program.rs`.

## Known limitations

- Only the v14 and v15 shapes above are recognised. A version that is not in
  `detect.rs` is treated by its shape, which is a guess.
- Values the walk cannot recover become `nil --[[ … ]]` in the output. They are
  counted and reported (`Values Not Recovered`) and the verdict is partial, but
  the code that used them does not behave like the original.
- A function whose code sits after Luraph's own start-up code in the first
  captured function is only re-split for v15 (`devirt/mod.rs`, `from_first`);
  for v14 the engine tries candidate roots instead.
- `capture.rs` needs the bundled Luau binaries; verify them with
  `python ../tools/build_luau.py --check`.
