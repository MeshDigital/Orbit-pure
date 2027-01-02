# Search and acquire engine: overhaul plan (2026-12-21)

**Archived 2027-01-02: done.** All four phases are merged (#932, #933, #934, #935) and shipped in 0.6.0. Checked against
the 0.7.1 code. Each step ends with what was built. Code references are to `origin/master` at `7b2696b4`.

**Deliberately not built, or left over:**

- S10: joining two queues at once, and the 10,000 rule.
- S13: an export of the raw replies for one track.
- S14: removing `AutoSearchService` strict mode, which is wired into many places.
- S15: pace changes. They were only for if the pace turned out to be the limit, and it did not.
- This plan records no before/after measurement on the live network. Its results come from replayed replies.

**Goal:** get the right lossless file for more tracks, with fewer searches, and always say honestly why a
track is still missing.

## Summary

ORBIT's search wording is mostly fine. The engine loses tracks *after* peers have answered:

1. It rejects peers who can send immediately, because their total queue looks long.
2. It gives up on peers it should wait for.
3. It spends about half its searches repeating the same words.
4. Its logs hide all of this, because replies are counted after filtering.

The plan fixes these in that order. Phase 1 brings most of the gain and is small. Phase 3 (waiting in a peer's
queue) is the largest piece and depends on Phase 1.

## What we measured

Live test on 2026-12-21: 52 of the user's own tracks (32 that ORBIT had never found, 20 that it had), ten query
styles each, 380 searches. A second test joined the queues of 26 peers with more than 120 queued files.

| Finding | Evidence |
|---|---|
| The queue limit is the biggest loss | Right lossless file available for **19** of 52 tracks today, **25** if peers with a free slot are accepted at any queue length |
| "Free slot" is reliable, queue length is not | 13 of 13 free-slot peers with more than 120 queued started within about 3 seconds. In the 52-track test, 175 of the 270 peers over 120 reported a free slot |
| Waiting often works | 6 of 13 busy peers started within two hours: after 8 seconds and 1.7, 11.5, 16, 35 and 113 minutes |
| Place in queue is a weak signal | One upload started from place 5,569. Another place stood still for about 90 minutes, then jumped from 592 to 245 |
| Most searches are repeats | 71% of 3,760 December searches repeated a query sent less than 10 minutes earlier. Of 636 queries that first came back empty, repeating rescued 19 |
| Skipping repeats halves the work | Replay of all 52 tracks: 118 searches in 18 minutes today, 57 searches in 9 minutes without repeats |
| A longer timeout does not help | 20 seconds found no extra tracks and took 39 minutes instead of 18 |
| A shortened title helps a little | 1 extra track, and none lost |
| Exclusions, adding `flac`, word order and wildcards found no extra tracks | Same count as, or lower than, the shortened title |
| Some names are silently blocked | Every search containing "Grafix", "Lady Gaga" or "Bad Romance" got no replies, while control searches before and after worked. They are not in the server's announced list |

**Limits of this evidence**

- 52 tracks, one afternoon, mostly drum & bass and house. Treat small differences as ties.
- "Available" means a matching file could be requested. The files were not downloaded.
- Times come from replaying recorded replies through a model of ORBIT's search slot, not from running ORBIT.
- Title-only and artist-only searches covered only about 15 tracks.
- The queue test used an account that shares nothing, which some peers refuse.

## Targets

Measured with the same track list before and after each phase (see S0).

| Measure | Today | Target |
|---|---|---|
| Right lossless file available | 19 of 52 | 26 after Phase 2, up to 28 with waiting |
| Searches for the 52 tracks | 118 | 60 or fewer |
| Time to search all 52 | 18 min | 10 min or less |
| Same words sent twice within 30 minutes | Common | Never, unless the user asks |
| Active places held by a waiting track | 1 each | 0 after the first 20 seconds |
| Tracks ending with a true, specific reason | Not measurable | All |

## Target design

```text
Track wanted
  -> Query planner        at most 2 different queries, checked against what was already sent
  -> Search budget        one shared pace; a search the user is watching goes first
  -> Raw replies          counted before any filter, with a reason for every rejection
  -> Availability         Now / Wait / Unreachable
  -> Ranking              right track first, then availability, then quality within the profile
  -> Candidate list       the best few sources, not just one
       Now   -> download
       Wait  -> join the queue, release the active place, keep looking slowly
       None  -> say why, then retry on a slow schedule
```

Four rules hold throughout:

- **The right track comes first.** Availability never makes a wrong match acceptable.
- **A long queue is a reason to wait, not to reject.** Reject only what cannot be used.
- **Never send the same words twice** in a short time.
- **Every outcome has a reason** the user can read.

---

## Phase 1: stop losing files that are available

### S0. Put the test bench in the repo (built)

**Why:** today's tools live in a temporary folder. Every later step needs a before/after comparison.

**Change**
- Add the fake Soulseek server and peers as a test fixture under `Tests/SLSKDONET.Tests`. It can send replies late,
  locked, over the queue limit or in the wrong format, and can hold a request in a queue.
- Add the live runner and the replay under `Tests/SearchBenchmark`, next to the other benchmarks. It stays manual,
  uses its own login, and keeps to 24 searches per 4 minutes. The replay runs ORBIT's own filter, ranking and matcher.
- Do not commit the track list or recorded replies: they contain other people's file paths.

**Done when** the fixture reproduces three known faults: a rejected peer logged as "0 peers", a free-slot peer
rejected for its queue, and a queued download dropped after 120 seconds.

### S1. One availability rule (built)

**Why:** a peer with 936 files queued and a free slot started in about a second. ORBIT rejects it in several places,
so changing one is not enough.

**Change**
- Add one shared rule: **Now** (free slot, or nothing queued), **Wait** (no free slot), **Unreachable** (offline,
  refused, or no answer).
- `SoulseekAdapter.Search.cs`: stop passing `MaxPeerQueueLength` as the library's `maximumPeerQueueLength`. The library
  applies it *before* ORBIT's own filter, so it would still drop these peers. Fix the response filter and
  `SearchFilterPolicy` to match.
- `SearchCandidateRankingPolicy`: no queue penalty when a slot is free. Today a 95-point match with a free slot scores
  about 105 with an empty queue but about 78 with 936 queued. More than 85 is needed to accept a file early; after a
  full search any file with a text match of 70 or more can still be chosen, ordered by `TieredTrackComparer`.
- Apply the same rule in `SearchCandidateFitScorer`, `ResultSorter`, `TieredTrackComparer`, `MatchScorer` and the
  fast lane (`FastLaneMaxQueue` is 0).
- Duplicate copies: prefer the peer with a free slot over the one with the shorter queue.
- `MaxPeerQueueLength` now applies only to peers **without** a free slot. Update its Settings text and the three
  quality profiles (200 / 120 / 50).

**Tests:** a free-slot peer with 3,000 queued is accepted and chosen; a busy peer over the limit is not chosen as
"Now"; a wrong track with a free slot never beats the right track.

**Done when** the bench shows at least 24 of the 52 tracks available under the default Strict profile.

**Result:** 25 of 52, up from 19, all of them the right track. Off switch: `FreeSlotIgnoresQueueLimit = False` in
`config.ini`.

**Known gap, closed 2026-12-28:** the matcher could give a wrong title by the same artist with the same length a score of
70 (length 40 + artist 30), enough to be acceptable, and counted a title found only in the folder name (every track of an
EP). The file name itself must now name the song (`TitleGate`); anything else stays at 60 at most and can only be picked
by hand. Replayed on 4,376 results accepted in the search logs, 165 are now refused; nearly all were another song.

### S2. Honest counts and reasons (built)

**Why:** for 33 of 52 tracks ORBIT would have logged "0 peers responded". For 26 of those, peers had answered. The
format, bitrate, sample-rate and queue counters were 0 in all 3,760 December searches, because the library filters
first and ORBIT counts afterwards.

**Change**
- Count inside the response and file filters, before anything is dropped: peers answered, files offered, and files
  rejected by format, bitrate, sample rate, queue and blocked phrase. Count locked files separately.
- Keep up to five sample file names per reason in the track's own log.
- Give each track one outcome: no replies, only locked files, only other formats, only busy peers, wrong track, or
  blocked name.
- When ORBIT has what it needs, end the search. Until now it ran on until its timeout and kept the only search slot.

"Blocked name" needs a comparison between tracks and follows in S7. The "51 files from 56 peers" wording (#870, part 2)
was already fixed in #877.

**Tests:** one fixture case per reason, each checking both the count and the wording.

### S3. Repair the remote queue (built)

**Why:** `SoulseekAdapter.TransfersAndSocial.cs` drops a peer after 120 seconds if it has not reported a queue position,
but ORBIT never asks for one. This cut off 20 downloads in December and is part of #866.

**Change**
- Ask with `GetDownloadPlaceInQueueAsync` after 15 seconds, then about every 2 minutes, and send the
  `QueuePositionUpdate` that the download row already listens for.
- Remove the 120-second rule and the 5-minute "not moving" rule here, and the 15-minute one in `DownloadHealthMonitor`.
- Give up only if the peer is offline, refuses, or stops answering for 15 minutes, or when the wait limit is reached.
- "Banned" and "File not shared" move straight to the next source. Today "Banned" does not.

The other half of #866 (searching again for a hand-picked file with cleaned names) was already done in #876.

**Tests:** the fixture holds a request for longer than 120 seconds and then sends it; a refusal moves to the next source.

**Until Phase 3, a waiting track still holds an active place.** Keep the wait limit at 60 minutes until then.

---

## Phase 2: search less, find more

### S4. One query planner (built)

**Why:** two planners are stacked. `DownloadDiscoveryService` runs three tiers (Dirty, Smart, Aggressive), and
`SearchOrchestrationService` turns each into up to three more queries. For most tracks these are the same words. The
network ignores case and word order, and the library drops one-character words such as the lone dash.

**Change**
- One planner builds the whole list for a track:
  1. Artist + full title
  2. Artist + shortened title (no remix, version or "feat." text), only if the words differ
- Compare queries by what is really sent: lower case, one-character words removed, order ignored.
- Verify remix and version against the *original* request when scoring, so a shortened query cannot bring in the wrong
  version.
- Build the text from the separate artist and title, without the dash. This only makes the logs clearer.
- Cut long queries at a word boundary. Today they are cut at exactly 80 characters, sometimes mid-word.
- Keep the `-mp3` exclusions for lossless profiles: they found the same tracks with less clutter.
- Drop the artist-only query for automatic searches. It brings back a flood of unrelated files.

**Tests:** a plain title gives one query, a remix gives two, and "Artist - Title" and "Title Artist" count as the same.

**Done when** the bench needs 60 searches or fewer and finds no fewer tracks than before.

**Built:** `SearchNormalizationService.PlanTrackQueries` gives the full and the shortened query, deduplicated by the
words the network sees; the orchestrator sends only the query it is given; `AutoCleanerService` is gone. Together with
S5 and S6, replaying the 52 recorded tracks took 81 searches instead of 241 and found the same 25, all right. The
"60 or fewer" target counted 50 tracks with one query each; 81 includes the shortened second query for the missing ones.

### S5. Remember results and retry slowly (built)

**Why:** a missing track is searched up to three times per session over three sessions, each time with every tier.
Repeating a query within minutes rescued 19 of 636.

**Change**
- Remember each query, when it was sent and how it ended. Don't resend it automatically within 30 minutes.
- Replace the three quick retries with a schedule: after 30 minutes, after 6 hours, then daily. A manual retry always
  searches at once.
- Send the background scan (`GhostAcquisitionOrchestrator`) through the same planner, memory and budget.
- Save the next retry time, so a restart does not start everything again.

**Tests:** use a fake clock; check that a restart keeps the schedule and that a manual retry skips the wait.

**Built differently:** a saved schedule instead of a memory of queries. A miss sets `PlaylistTracks.NextSearchAt`
(patch 53): 30 minutes, then 6 hours, then daily. The queue loads only tracks that are due, and a manual retry clears
it. The third miss in a row tries MP3 at once if the profile allows MP3, and waits a day if it is lossless only. The
background scan uses the same schedule. In the replay a missing track gives up after 15 seconds instead of 69.

### S6. Keep the best few sources (built)

**Why:** ORBIT keeps one source and, at most, a runner-up whose failover is off by default. Of the 26 tracks available in
the test, 19 had more than one source.

**Change**
- Keep up to five ranked sources from a search, with their availability.
- If one fails, use the next **without a new search**.
- Prefer a correct lossless copy available now over a slightly better one that needs a wait.
- If the list is more than an hour old, search again before relying on it.

**Tests:** the first source refuses and the second is used, with no extra search sent.

**Built:** up to four other right files from other peers are kept for an hour and tried in turn without a new search.
Two dedupes keyed on artist + title had been folding every copy of a song into one; automatic searches now key on
user + file. Because a search stops at the first good enough match, only 6 of the 25 found tracks had spares in the
replay. Waiting 1.5 seconds longer for more replies made no difference and was not kept.

### S7. Recognise blocked names (built)

**Why:** 26 different Grafix searches in December produced nothing usable, and each was retried as if the track were rare.

**Change**
- Suspect an artist when three different titles get no raw replies at all while other searches in the same few minutes
  do. This needs S2.
- Show "Soulseek seems to block searches for this name", stop the automatic retries, and check again weekly.
- Say "seems": this is inferred, not announced by the server.

**Not included:** automatic ways around a block. See decision 1.

**Built, with one extra check:** 7 of the 52 recorded tracks got no reply at all, most by artists nobody blocks, so
silence alone is not enough. After three silent titles, ORBIT searches once for the artist's name alone. Only if that
is silent too does it mark the name for a week ("Name blocked?"); any reply clears it. Retry always searches. It is
kept in memory, so a restart learns it again.

### S8. One timeout, one default (built)

**Why:** `AppConfig` says 20 seconds, `ConfigManager` falls back to 6, and saved settings hold 6. The right first reply
came within 2.5 seconds for every track found, and 6 seconds lost none.

**Change**
- Use 6 seconds everywhere, for new and existing installs, and correct the comment that argues for 20.
- Check the other limits built on the old value (`MinSearchDurationSeconds`, the brain buffer).
- The slow first search of a session (#870, part 1) is the 20-second idle timeout, which starts again with every reply.
  6 seconds shortens it; add a longest total time as well.

**Built:** new installs default to 6 seconds and a 5-second minimum, matching the fallbacks; saved settings are
untouched. Automatic searches end after 20 seconds even while replies keep coming; searches the user starts are not
capped.

---

## Phase 3: wait for a peer without blocking the queue

### S9. Give the active place back (built)

**Why:** the user allows 8 active tracks. One slow peer can hold a place for an hour while doing nothing.

**Change**
- Three groups: **Active** (searching or downloading, up to the user's limit), **Waiting for peer** (up to 50), and
  **Up next**.
- After requesting a file, allow 20 seconds for it to start. If it hasn't, move the track to Waiting and release its
  place in `_downloadSemaphore`.
- Reuse the existing `Queued` state, which already means "queued at the peer". No new state is needed.
- When a peer starts sending, take an active place. If all are busy, allow up to 2 extra downloads instead of turning
  the peer away.
- Release each place exactly once. This is the riskiest part: today one `finally` block covers the whole life of a track.

**Tests:** 8 waiting tracks still let 8 others run; places never leak after success, failure, cancel, pause or lost
connection; no more than 2 extra downloads run.

**Built:** `ActivePlace` gives each track's place back exactly once, whatever path it takes. After 20 seconds queued
at a peer the place goes to the next track; when the peer starts, the track takes one back, or an extra one if all are
busy. **Changed:** extra places are not capped at 2. The transfer has already started when we learn of it, and
refusing it would lose our place in the queue; instead, extras are paid back before any new track may start. The
same-peer limit went from 1 to 3 requests, because a second track from a peer we were queued at waited holding a place.
Tests run the real download loop with one place: a queued track lets the next one start, and the place count returns to
zero afterwards; 8,000 give/take cycles from four threads leak nothing.

### S10. Rules for waiting (partly built)

| Situation | What ORBIT does |
|---|---|
| Another correct lossless copy is available now | Take it; don't wait |
| Only busy peers have it | Join up to 2 queues; when one starts, cancel the other |
| Total queue above 10,000 and no free slot | Don't join; treat as unreachable |
| Not started after 30 minutes | Search once more, but **keep the place** |
| Place moves steadily | Show an estimate after 10 minutes |
| Place does not move | Show the place and time waited; never give up for this reason alone |
| Peer refuses | Next source at once |
| Peer offline or silent for 15 minutes | Next source |
| Waited 6 hours | Leave the queue and return to the retry schedule |
| Several files from the same peer | At most 3 requests at a time |

The numbers are starting points from a small test. Keep them together in one place, and review them after two weeks
of real use.

**Built:** the 30-minute search (leaves only for a copy that can start at once), the 6-hour longest wait
(`LongestPeerWaitMinutes`, replacing the 30-minute `MaxQueueWaitTimeMinutes`), up to 3 requests per peer, and leaving
a queue or a stall now tries the saved sources first. Refusals and offline peers were handled in Release A.
**Not built:** joining two queues at once, and the 10,000 rule: the "max queue" setting (120 by default) already turns
away busy peers with long queues.

### S11. Survive a restart (built differently)

**Change**
- Save waiting tracks: track, peer, file, when joined, last known place.
- Ask again at the next start, spread over a few minutes. The old place may be lost.
- Schema change through `SchemaMigratorService` raw SQL, with `FreshDatabaseSchemaParityTests` green.

**Built without a schema change:** the crash journal already saved the peer and file of every download, waiting or
not, and threw them away at the next start. It now also keeps the bitrate, format, sample rate and length, and a
restart asks the same peer for the same file again, spread over three minutes and still checked against the quality
settings. Entries over a day old, or written by an older version, search as before.

### S12. Show it (built)

**Change**
- Before requesting: `Free slot · 3,126 queued · 6 slots`.
- While waiting: `Waiting · place 415 · 6 min`, plus an estimate only when the place is moving.
- A Waiting count and filter in the Downloads page, with "Try another source" and "Stop waiting".
- Peers report how many upload slots they have and whether one is free, never how many are free. Don't imply otherwise.
- Follow `DOCS/UI_DESIGN_SYSTEM.md`: mono font for numbers, designed empty state, no coloured pills.

**Built:** queued rows read `Waiting · place 415 · 6 min`. Their one action was a disabled "Start now"; it is now
"Try another source". The Downloads overview already counted "N in a peer's queue", and the Queued filter already
includes them, so no new filter was added. A download's details already showed the peer's free slot and queue (#848);
the number of upload slots isn't in search replies, so it isn't shown.

---

## Phase 4: explain, tidy and tune

### S13. "Why is this missing?" (mostly built)

- One panel per track: queries sent, peers that answered, files offered, reasons for rejection, and next retry.
- An export of raw replies for one track, made only when the user asks.
- The feedback zip gets counts and reasons, not peers' names or file paths.
- When only lossy copies exist, say so and offer "Get the MP3". 16 of the 24 tracks with no reachable lossless copy had
  one. Never switch automatically on a lossless-only profile.

**Built:** a track that failed because every file was another format offers "Get the MP3" in its menu and details bar,
only when the profile doesn't already allow MP3; that track alone then searches for an MP3. Building it found a bug: a
track put on hold for MP3 checked its files as lossless, so it rejected every MP3 it found. A track's details now show
"Last search" (for example `2 searches · 12 peers answered, but only with other formats (31 files).`) and "Next search".
The feedback zip replaces peers' names and their file paths in the run logs with `<peer>` and `<peer file>`.
**Not built:** the export of raw replies for one track.

### S14. Remove what no longer has a job (partly built)

- The three-tier cleaner and the lane cascade, once S4 replaces them.
- `AutoSearchService` strict mode, which is off by default. It adds `minbitrate:320` and `mfs:` to the query. The library
  sends these as ordinary search words, so few files could ever match.
- The MP3 hedge search, also off by default.
- Settings that no longer do anything. Check each one before removing it.

**Built:** the cleaner went in S4. `minbitrate:`/`mfs:`/`ext:` are no longer added to queries, and the MP3 hedge search
and its two settings are gone (they were never read from `config.ini`). **Not built:** removing `AutoSearchService`
strict mode itself. It is wired into many places, so it needs its own change.

### S15. Pace, only if still needed (not built)

- Keep one shared budget of about 24 searches per 4 minutes across manual, automatic and background searches. The live
  test sent 380 at that pace without a ban.
- Do not run searches side by side yet. The pace is already the limit, so it would gain little.
- Try Soulseek's separate wishlist search for the background scan, and measure it before adopting it.

**Not built:** after S4–S8 a 25-track list sends 81 searches instead of 283, so the pace is not the limit any more.

---

## Order and releases

| Release | Steps | What the user notices |
|---|---|---|
| **A** | S0–S3 | More tracks found; queued downloads stop disappearing; truthful messages |
| **B** | S4–S8 | Large lists finish in about half the time; blocked names are explained |
| **C** | S9–S12 | Slow peers no longer hold up everything else |
| **D** | S13–S15 | Clear reasons for every missing track |

- One pull request per step, each with its own tests and a before/after bench result.
- S1 must not ship without its ranking part, and S9 needs S3 and S6.
- Every release bumps `CurrentSetupVersion` (now 25) and refreshes the "What's new" items.
- S1, S4 and S9 get a temporary off switch for one release, so a bad result can be reversed without a new build.

## Risks

| Risk | How we limit it |
|---|---|
| A peer claims a free slot but does not start | After 20 seconds, treat it as busy and use the next source |
| Looser queue rules bring in worse matches | The right-track check is unchanged and runs first; the bench counts wrong matches |
| Leaked or doubled active places in S9 | One owner per place, tests for every way a track can end, and an off switch |
| Search ban | One shared budget and far fewer searches |
| Bothering peers with status requests | About one every 2 minutes per peer, and only while waiting |
| A false "blocked name" | Needs three titles and a working control; checked again weekly; manual search always allowed |

## Decisions needed

1. **Blocked names.** Recommended: explain and stop. A title-only search did find one Grafix track, but the block looks
   deliberate and going around it could put the account at risk. Leave it as something the user can do by hand.
2. **Longest wait.** Recommended: 6 hours. The longest successful wait in the two-hour test was 113 minutes.
3. **MP3 when no lossless copy is reachable.** Recommended: offer it per track, never automatically.
4. **Release A on its own, or together with B.** Recommended: on its own. It is small and brings most of the gain.

## What we will not do

- Raise the timeout to 20 seconds.
- Add more query variations, word orders or wildcards.
- Rank peers by queue length alone.
- Use several accounts to get around the search limit.
