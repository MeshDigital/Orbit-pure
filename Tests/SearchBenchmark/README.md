# Search benchmark

Measures how many tracks from a list ORBIT would find, and whether it picks the right file. It uses
ORBIT's own filter, ranking and matcher, so run it before and after a change to any of them. It
belongs to `DOCS/archive/plans/SEARCH_AND_ACQUIRE_OVERHAUL_PLAN.md`, step S0.

It isn't part of the app build or the unit tests.

## Run

1. Make a list of at least 50 tracks. `seconds` is optional, and the matcher is stricter with it:
   ```json
   [{ "artist": "Artist", "title": "Track (Someone Remix)", "seconds": 214 }]
   ```
2. Record the network's replies once, about 10 seconds per track:
   ```
   dotnet run --project Tests/SearchBenchmark -- record tracks.json replies.jsonl
   ```
3. Replay them as often as you like, in seconds and without a network:
   ```
   dotnet run --project Tests/SearchBenchmark -- replay tracks.json replies.jsonl
   ```

## Good to know

- **Don't commit the list or the replies.** Peer names are hashed, but file paths are other people's folders.
- **Recording logs in with a random throwaway name.** It never uses your account, and it stops when
  the server objects. Keep the pace: the server bans fast searchers. Don't start it several times in
  a row either: the fourth login within half an hour got no answer.
- **Check the tracks with 0 replies.** The first search after logging in once got none, although the
  same search had 599 replies minutes earlier. Remove that line from the replies file and record again.
- **"Picked" means a matching file could be requested.** Nothing is downloaded.
- **Compare runs on the same recording.** Who is online changes by the hour.

## Reference result

52 tracks recorded on 2026-12-21, Strict profile: 19 picked when the queue limit also applies to peers
with a free slot, 25 when it doesn't. All picks were the right track.
