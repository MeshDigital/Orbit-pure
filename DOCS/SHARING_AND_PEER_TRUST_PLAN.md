# Sharing and peer trust: findings and plan (2026-12-22)

Two sides of the same network: how ORBIT judges the peers it downloads from, and how it serves the
peers that download from it.

## What ORBIT does today

### Judging peers it downloads from

- **Per-track skip.** A peer that fails a track is not asked for that track again (`DownloadContext`
  blacklist). Retry clears it; a restart forgets it. Works as intended.
- **Reliability score** (`PeerReliabilityService`, stored in `PeerReliability`). It moves a peer's
  ranking by at most about 5 points (a free upload slot is worth 12), so it ranks rather than bans.
  Its faults:
  - Our own stops count as the peer's failure: a cancel, a pause, closing the app, and every queue
    ORBIT leaves on purpose (the 6-hour limit, a free copy elsewhere, "Try another source"). Leaving
    a queue is even recorded as a *stall*.
  - One stall found by the health monitor counts twice: once by the monitor, once more when its
    cancel ends the transfer.
  - Nothing fades. 5 attempts without a completion rank a peer last for good, even when the cause
    was ours, months ago.
- **Block list** (`AppConfig.BlacklistedUsers`). Filters search results, but `config.ini` never loads
  or saves it, so it is always empty.

### Serving peers

- **The sharing switch doesn't stop sharing.** "Share my library on Soulseek" only changes the counts
  sent to the server. With it off, peers still get search replies, can browse every folder and can
  download any file. Turning it off doesn't send zero counts either.
- **No limits per person.** Every request is accepted and started at once; the only brakes are
  Soulseek.NET's one upload per person and 10 in total. One person can queue the whole library.
- **No speed limit and no settings.** Slots are a constant (10); the speed is unlimited.
- **Wrong answers to peers.** ORBIT always reports an empty queue and place 0, and counts waiting
  uploads as busy slots, so 10 requests from one person make it report "no free slot" to everyone.
- **Uploads can't be stopped** once started (`CancellationToken.None`).

## Plan

### Peer trust (loosen)

1. Only the peer's own failures count: rejected, couldn't connect, stalled or broke off. A cancel and
   leaving a queue don't.
2. A stall counts once.
3. The score uses finished attempts (completions against failures), not requests.
4. History fades: completions, failures, stalls and bytes halve every 14 days (one new column,
   `CountsAgedAtTicks`, patched in by `SchemaMigratorService`).

The per-track skip stays as it is.

### Sharing (protect)

1. **One upload queue** (`Services/Sharing/UploadQueue`) decides who uploads next: a set number of
   slots, at most one upload per person, and people take turns, so one big request can't hold the
   queue.
2. **Limits, in Settings → Library → Sharing:**
   - upload slots (default 10, 1–20);
   - files waiting per person (default 100). Past it ORBIT answers "Too many files", the standard
     reply other clients understand;
   - total upload speed in KB/s (default 0, no limit), Soulseek.NET's own limiter, applied at once;
   - blocked people: they get no search replies, no browsing and "Banned" on a request, and ORBIT
     doesn't download from them. The list is now saved.
3. **The switch works.** Off: no search replies, no browsing, no downloads, waiting and running
   uploads stop, and the server is told zero files. Chat image attachments, which are sent to one
   person on purpose, still work.
4. **True answers:** a free slot only when a new request would start now; the real number waiting;
   an estimated place in the queue for each file.

### Download gate (follow-up, optional)

Off by default; Settings → Library → Sharing → "Ask for a word before downloads".

- The first time someone asks for a file, ORBIT sends them a four-digit word in chat (the common
  gate-bot wording, English and German) and accepts the request but holds it: their client shows it
  queued, and held files don't count against other people's places or the free-slot answer.
- A reply with the word unlocks them for 7 days and their files join the queue. Unlocks are saved
  in `download-gate-unlocks.json` next to config.ini.
- No reply within an hour: their held files are dropped. Asking again while the word is still good
  (24 h) is turned down with "Reply to my chat message to unlock downloads". After 24 h they get a
  new word, so one person gets at most one word a day.
- The message is the user's own if they set one (Settings, "Message with the word"): `{word}` becomes the
  word, `{days}` the unlock days; without `{word}` the word is added at the end; empty means the standard
  text, which other clients' auto-solvers recognise.
- Trusted people skip it. Files queued before a word went out (the gate was just turned on) are not
  held. Turning the gate off starts held files at once.
- It stops scrapers that never read chat. Clients that answer gate bots, ORBIT's own auto-solver
  included, get through.

### Not in this change

- An uploads view listing who is downloading what.
- Keeping the upload queue across a restart (other clients ask again).
- Priority for friends or for people who share.
