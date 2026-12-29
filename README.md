# Fischer

A Discord deobfuscation, ticket and moderation bot — rewritten in Python.

Every message the bot sends is a Discord **embed**, the whole pipeline is
asynchronous, and the repository is laid out so the bot, the deobfuscator
engines, tests and runtime data each have one obvious home.

```
.deobf → pick an engine → result embed with preview + attached file + Download/Upload buttons
```

---

## Quick start

```bash
python -m venv .venv
source .venv/bin/activate          # Windows: .venv\Scripts\activate
pip install -r requirements.txt    # pip install -r requirements-dev.txt for tests/lint

cp .env.example .env               # then set DISCORD_TOKEN
python run.py                      # or: python -m bot
```

Requirements: **Python 3.10+**. Optional: `uvloop` on Linux/macOS for a faster
event loop (`pip install uvloop`, picked up automatically).

Enable **Message Content**, **Server Members** and **Guild Presences** in the
Discord Developer Portal → Bot → Privileged Gateway Intents.

---

## Repository layout

```
bot/                     the bot (Python package)
  app.py                 client, lifecycle, global error handling
  config.py              .env + deobfuscators.json → frozen Settings
  checks.py              command-channel / custom-status / owner / moderator checks
  embeds.py              every embed the bot sends is built here
  parsing.py             pure argument parsers (durations, mentions, fences, …)
  state.py               JSON documents (honeypot, tickets, moderation), atomic writes
  store.py               in-memory job store with TTLs for result buttons
  net.py                 hardened HTTPS fetcher (DNS-pinned, no redirects, 10 MiB cap)
  runner.py              runs an engine as an async subprocess and reads its output
  uploads.py             Rubiš / Pastefy uploads
  transcripts.py         Discord-styled HTML ticket transcripts
  views.py               buttons, selects and persistent component views
  responses.py           safe interaction replies
  cogs/                  deobfuscation · moderation · tickets · honeypot
engines/                 deobfuscator engines (sources + bundled Luau runtimes)
  luraph/                25ms/  MoonSecV3/  MoonVeilv145/  Promotheus/
data/                    runtime state (git-ignored) — honeypot/ticket/moderation JSON
tests/                   pytest suite (105 tests, no network or Discord needed)
deobfuscators.json       engine list consumed by the bot
```

---

## Commands

| Command | Where | Who | What |
| --- | --- | --- | --- |
| `.deobf <code \| URL \| attachment>` | command channel | custom status | queue an input and pick an engine |
| `.fetch <URL>` / `.get <URL>` | command channel | custom status | fetch a URL, return an embed with the file attached |
| `.ticket` | command channel | anyone | post/refresh the ticket panel |
| `.honeypot` | command channel | anyone | post/refresh the honeypot panel |
| `.mute` `.unmute` `.kick` `.ban` `.unban` `.timeout` | anywhere | moderators | member state (`30s`, `5m`, `2h`, `3d`, `-1` = permanent) |
| `.warn` `.warns` `.remove-warn` | anywhere | moderators | warning history |
| `.purge <1-100>` | anywhere | moderators | bulk delete |
| `.setup` | anywhere | moderators | deny `Send Messages` for the mute role in every channel |
| `.giveaway "name" "reward" <winners> <hours>` | anywhere | moderators | button-entry giveaway (or `name \| reward \| winners \| hours`) |
| `.mod` `.unmod` `.roleapply` | anywhere (`.roleapply`: command channel) | bot owner | moderator roles / bulk member role |

`.deobf` also accepts a code block, plain code, a bare HTTPS URL, a replied-to
message (including forwarded snapshots), or an attachment on either message.

**Custom status gate:** `.deobf`, `.fetch` and `.get` require
`https://discord.gg/RHnxt66aUh` in the author's custom status. The eligibility
cache is primed from the gateway's initial presence payload and maintained from
`on_presence_update`.

---

## Engines

`deobfuscators.json` lists the engines; paths are relative to the repository
root and `{input}` / `{output}` are substituted for you. `Completeness` may be
`luraph` (percentage parsed from the engine's JSON events, anything under 95% is
marked partial) or anything else (any non-empty `warnings` array marks the
result partial).

| Engine | Executable in the JSON | Needs |
| --- | --- | --- |
| Luraph | `engines/luraph/luraph-deob.exe` | its `bin/` folder (bundled) |
| 25ms | `dotnet engines/25ms/bin/fable.dll …` | .NET 10 SDK — build with `engines/25ms/build.ps1` |
| MoonSec V3 | `dotnet … MoonsecDeobfuscator.dll …` | .NET 10 — `dotnet build -c Release` in `engines/MoonSecV3` |
| MoonVeil | `dotnet … MoonVeil.dll …` | .NET 10 SDK + `luau` on `PATH` |
| Prometheus | `node engines/Promotheus/bin/pdeobf.js …` | Node.js 18+ |

The bot prepends the bundled Luau binary folder (`engines/luraph/bin/<os>-<arch>`)
to the subprocess `PATH`, so MoonVeil finds `luau` without extra setup. For the
Luraph engine it also exports `DEOB_ROOT` (its own directory) and
`DEOB_MIN_COMPLETE=0`. Engines run with a **180-second** timeout and may write at
most **10 MiB**.

Rebuild instructions per engine are in each engine's own `README.md`. Compiled
output (`obj/`, `bin/Release`, `engines/25ms/bin`) is git-ignored.

---

## Configuration

`.env` is read on start-up (BOM/CRLF tolerant). `.env.example` documents every
key; the important ones:

| Key | Default | Purpose |
| --- | --- | --- |
| `DISCORD_TOKEN` | — | **required** |
| `PREFIX` | `.` | command prefix |
| `BOT_OWNER_ID` | built-in owner | one or more comma-separated owner IDs |
| `COMMAND_CHANNEL_ID` | `1587029453840846989` | where `.deobf`/`.fetch`/`.ticket`/`.honeypot` work |
| `HONEYPOT_CHANNEL_ID` | `1586975629642047499` | trap channel |
| `TICKET_PANEL_CHANNEL_ID` / `TICKET_CATEGORY_ID` / `TRANSCRIPT_CHANNEL_ID` | — | ticket plumbing |
| `STAFF_ROLE_ID` / `MODERATOR_ROLE_IDS` | — | staff and moderator permissions |
| `MUTE_ROLE_ID` / `MEMBER_ROLE_ID` | — | mute role, auto-assigned member role |
| `MOD_LOG_CHANNEL_ID` | — | moderation log |
| `WELCOME_CHANNEL_ID` / `GOODBYE_CHANNEL_ID` | unset | leave empty to disable join/leave embeds |
| `REQUIRED_STATUS` | the invite link | custom-status gate text |
| `RUBIS_API_KEY` / `PASTEFY_API_KEY` | unset | enables the upload providers |
| `NORDVPN_PUBLIC_IP_PREFIX` | unset | first three octets of the VPN exit address; when set, the bot exits if its public IP leaves that prefix |
| `STATE_DIR` / `DEOBFUSCATORS_FILE` | `data` / `deobfuscators.json` | file locations |

Every ID that used to be hard-coded in the Rust sources is now a default, so an
existing deployment keeps working with no `.env` changes.

---

## What changed in the rewrite

### Everything is an embed

No message is sent as plain text: results, errors, usage hints, ticket panels
and notices, moderation confirmations, logs, welcome/goodbye, giveaway
announcements. `bot/embeds.py` is the only place that constructs an embed, and a
test enforces that no cog sends `content=` or builds a raw `discord.Embed`.

Mentions (ticket opener, staff role, giveaway winners) are rendered inside the
embeds with `allowed_mentions` set, so they are still clickable — Discord simply
does not raise a push notification for mentions that live inside an embed.

### Faster

| Area | Rust bot | Python bot |
| --- | --- | --- |
| HTTP fetching | new `reqwest::Client` per request | one pooled `aiohttp` session + cached DNS |
| DNS safety check | resolve, then connect | enforced in the resolver, so the checked address *is* the connected one, with a TTL cache |
| Temp action expiry | 15 s polling loop | one task per action, waking exactly on time |
| Giveaway draw | entrants verified one request at a time | verified concurrently (5 at a time) |
| `.roleapply` | roles granted sequentially | concurrent with a bounded semaphore |
| `.purge` | delete one message at a time | `Channel.purge` (bulk delete where possible) |
| Start-up | state files read sequentially | read in parallel |
| Welcome/goodbye count | extra `GET /guilds/{id}` per join | cached `guild.member_count` |
| Job storage | unbounded maps | TTL-bounded store, so memory stays flat |
| Event loop | — | `uvloop` used automatically when installed |

### Cleaner

* One package per concern (`config`, `state`, `net`, `runner`, `views`, cogs)
  instead of one 1 700-line `main.rs`.
* All configuration in `.env`; no snowflakes buried in command code.
* Atomic state writes (temp file + `os.replace`) so a crash cannot truncate a
  state file.
* Engine failures, timeouts, permission errors and expired interactions are
  reported as embeds instead of killing or silently stalling a handler.
* Rust build files, a duplicated 33 MB `executable/` tree, nested engine `.git`
  directories, `obj/` build output and test `.lua` fixtures were removed;
  engines now live under `engines/`.

### Behaviour notes

* The VPN exit-address guard is now **optional**: set
  `NORDVPN_PUBLIC_IP_PREFIX` to enable it (it was mandatory before). If the
  check fails the bot shuts down.
* The ticket panel and honeypot panel are refreshed automatically after a
  reconnect.
* Ticket/honeypot/giveaway buttons are registered as persistent views, so they
  keep working after a restart. Deobfuscation results are in-memory by design
  and expire after an hour (pending inputs after 15 minutes).
* A transient Discord error while expiring a mute/ban/timeout or drawing a
  giveaway is retried every 60 s instead of being dropped.

---

## Development

```bash
pip install -r requirements-dev.txt
pytest            # 105 tests, no network or Discord credentials required
ruff check bot tests
```

The test suite covers argument parsing, state round-trips (including the exact
JSON the Rust bot wrote), the public-address guard, engine execution against a
real subprocess, transcript rendering, and the "every message is an embed" rule.

---

## Security

* `.env` is git-ignored. **Rotate `DISCORD_TOKEN`, `RUBIS_API_KEY` and
  `PASTEFY_API_KEY`**: an earlier version of this repository shipped a
  `Fischer.zip` archive that contains them in its history.
* URL fetching is limited to `https`, rejects embedded credentials, refuses any
  host that resolves to a non-public address, does not follow redirects, and
  caps bodies at 10 MiB.
* The bot only asks for the intents it uses.
