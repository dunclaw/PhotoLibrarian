# Library index maintenance

**Manage Library Folders** links to **Settings > Library > Index maintenance**.
Start with **Check library index** to see what can be verified before deciding
whether to repair.

The persistence contract is **files and associated metadata are authoritative;
SQLite is a rebuildable index/cache**, not a separate library that must be
copied to move the photos. Tags, flags, and people assignments are written to
the media or its XMP sidecar; duplicate hashes, thumbnails, and recognition
embeddings are derived caches. Always move associated sidecars with the photos.

## Check the library index

**Check library index** compares a read-only snapshot of indexed paths with a
live scan of the watched folders, honoring each folder's subfolder setting.
It counts indexed files confirmed missing and supported files found but not
indexed. An incomplete check reports paths that were unavailable,
inaccessible, or skipped, such as symbolic links or reparse points. It does
not count unverified paths as missing. Canceling does not show final counts.
A close request during the check cancels it and keeps Settings available for
the result.

The check does not write to the index, photos, or sidecars. It does not match
moves, decide which entries to remove, or predict the number of changes repair
would make. Files and the index can change during or after the scan, so
**Repair library index** always scans again. Check, repair, and index backup
actions in Settings run separately.

## Repair the library index

**Repair library index** reads local files and updates the existing SQLite
database incrementally; it does not drop, recreate, or vacuum the database.
Newly discovered or changed media is indexed through the normal indexing service.

Repair removes stale entries for files verified missing from accessible watched
folders, after attempting exact-identity move repair and indexing available
files. A second folder scan confirms that candidates are still absent and
storage is still accessible. Eligible image rows and derived cache rows
(tags, face regions, hash cache, search entries) are removed in one transaction
when no pending unexported write (`face_metadata_export_required`) remains.
Because portable metadata is already written to the photo or its sidecar during
editing, ordinary deleted files are cleaned up automatically; only missing
photos with a pending unexported people-metadata write are retained and reported
as an unresolved issue. Restore the photo and associated sidecars and retry
repair. No photos or sidecars are deleted.

Automatic background indexing (on startup, after browsing settles, and on
Refresh) and live filesystem watcher notifications also prune confirmed-missing
entries on online, accessible watched folders using the same watched-root
safety checks and pending-export protection, and the grid hides confirmed-missing
files under accessible folders so deleted files never appear as empty thumbnails.

Entries on unavailable storage, in unreadable directories, or outside the
watched scan scope remain indexed. A false filesystem existence check alone is
never sufficient evidence for removal. Symbolic links and other reparse points
are skipped and reported rather than followed.
Before each scan of a watched root, including the cleanup rescan, repair checks
its directory components in order from the volume or share down. If an
ancestor is a junction or another reparse point, or its attributes cannot be
read, repair reports that path and skips the watched folder. Queued directories
are still checked immediately before enumeration. Entries remain available for
retry after the original accessible location is restored. These are path-based
checks, not a filesystem snapshot: they do not detect volume/share redirection
or guarantee that a path stays unchanged after it was checked.

A move or rename is repaired only when an existing duplicate-scan SHA-256
cache entry still matches the indexed file size and modification time, and
exactly one newly found file has the same full content hash. Ambiguous matches,
stale hashes, and files with sidecar state that cannot be verified are not
treated as moves. Available destination files are indexed independently, and
the old missing paths are eligible for cleanup only if they hold no protected
metadata. No filename-only matching is used.

If any watched location or entry cannot be scanned, or a possible hash
candidate cannot be inspected or read, repair skips all move matching and
missing-entry cleanup for that run and reports the cause. Accessible files
are still indexed independently. If a destination is indexed during that
partial run, a later retry will not automatically transfer the old row to it;
the old row remains when it contains protected metadata.

Canceling or encountering an error keeps already completed per-file indexing
and relocation work. Cancellation or failure during missing-entry cleanup rolls
back the entire cleanup batch, including cascaded rows.
The result reports only committed removal counts and includes any cleanup
failure. Retrying scans the same watched folders and safely resumes; incomplete
or unavailable locations are reported rather than presented as a successful
complete scan. Filesystem watcher delete and missing-directory notifications
verify that the owning watched root and its ancestors are still online and
accessible (with no reparse points) before pruning entries without pending
unexported writes; a transient storage loss or unplugged drive never empties
the library.

The maintenance action never modifies or deletes photo originals or writes
sidecars. Files with a pending people-metadata export are reported and skipped
so maintenance cannot cause a sidecar write. A unique exact-hash move retains
the image ID and its associated cache rows. Confirmed deletions retain potentially
unexported values, including those in old development databases. The retention
check reads current database state inside the cleanup transaction, so metadata
added after the scan is also protected. Edit files, sidecars, and session edit
history are not modified. There is no automatic whole-cache backup for this
incremental cleanup; a destructive rebuild and its recovery design remain out
of scope.

## Save an index backup

Use **Settings > Library > Index maintenance > Save index backup** and choose a
folder on a local drive. PhotoLibrarian saves a uniquely named `.db` file and
shows its path once the copy is validated. It does not overwrite an existing
file. The snapshot includes committed changes in SQLite's write-ahead log
(WAL); uncommitted changes are not included. It runs separately from
**Repair library index** without pausing routine index writers.

The database may contain full file paths, cached metadata such as tags and
locations, and face index data including names and embeddings. Store it
somewhere private. It is not a photo backup and does not replace photos and
their portable metadata or sidecars. It does not change originals, sidecars,
or the live index, and Settings does not restore or import snapshots.

Cancel is observed before and after the synchronous SQLite copy, not during
it. A close request during export asks it to cancel and leaves the window
open so you can see the outcome. A failed or cancelled run may report an
unpublished `.partial` file. Do not use it to recover the index; retry the
backup after resolving the reported issue.

## Check an index backup

Use **Settings > Library > Index maintenance > Check index backup** and choose a
completed local `.db` file from **Save index backup**. The check runs SQLite's
integrity check and verifies that the core PhotoLibrarian index tables and
identifying columns are present. It rejects `.partial` files, databases open
for writing, WAL-format files (even without companions), hard-linked files, and
files with adjacent `-journal`, `-wal`, or `-shm` entries. Use an exported copy
rather than copying the live database or deleting its companion files.

The check is read-only: it changes neither the selected file nor its folder,
the live index, photos, or sidecars. You can cancel from Settings; a close
request asks the check to cancel and keeps Settings available for the result.
Passing does not restore or migrate the database, recover missing files, or
guarantee the backup contains every record or that the indexed photos still exist.

A snapshot does not make a clean rebuild safe. Old cache-only state and
pending people exports still require preservation, and unavailable folders
cannot be reconstructed from their photos until those folders are accessible.

## Incremental recognition

Startup still enumerates watched files to discover additions and ordinary external
changes. Cached files whose photo and associated face/tag sidecar size/timestamp
snapshots are unchanged skip metadata parsing and tag-row comparisons. These
snapshots are an optimization, not proof of content identity: watcher notifications,
**Refresh**, and **Repair library index** verify file and sidecar hashes, including
edits that preserve size and timestamps. Changes made while the app was closed
that preserve every snapshot require an explicit Refresh or repair.

Recognition uses a separate, versioned source identity. For JPEG, PNG, TIFF, BMP
and other embedded-writable formats (including HEIC/JPEG-XR) with working Windows
codecs, this is a SHA-256 of full-resolution, oriented,
color-managed BGRA8 pixels and dimensions, not a thumbnail or perceptual hash.
Descriptive metadata edits therefore do not invalidate recognition. Initial or
changed sources require local decoding to establish this identity; stable startup
does not. RAW and other formats conservatively use a full-file SHA-256. Their
sidecar-only adjustment/metadata edits do not invalidate recognition, but embedded
changes do. No claim is made that every camera/codec supports metadata-independent
identity. Changes invisible in the recognition decoder's BGRA8 input are treated
as the same recognition input.

Face metadata refresh preserves embeddings and completion for unchanged face
geometry, including name/review changes. New or moved regions still require
embeddings. Face detection and embeddings are derived cache data; rebuilding a
cache can rerun face inference without losing portable people decisions.

The existing schema-1 `plib:TagMetadata` document has an optional `sourceIdentity`
field. Its scan version is restored only when that identity matches the current
source; stale or older unbound completion does not suppress inference. Tag values,
sources and confidence still import independently. Background tagging, selected
review and manual keyword edits retain this binding. No bookkeeping keywords
are added. Embedded provenance is read back before accepting success; codecs
that fail to retain it use the existing sidecar fallback. An explicit portable
tag-sidecar packet is authoritative, and subsequent tag writes keep it current
until migration, rather than leaving stale sidecar provenance behind.
Tagging completion also includes non-default output settings and model
directory, in addition to the model/pipeline version. Metadata-write failure and
cancellation leave unfinished work retryable; unavailable photos retain their
cache entries.

## Composite descriptive tags

A slash-separated value such as `Auto/animal/mammal/dog` is one explicit
keyword in the photo (or its XMP sidecar) and one item in the Information
panel's descriptive tags. The SQLite cache stores that explicit value with its
source and confidence. A separate, indexed path-membership table derives
`Auto`, `Auto/animal`, and `Auto/animal/mammal` for navigation and refinement;
those paths are never exported as extra keywords. Tree counts are distinct
photos at each level, including when a photo has several sibling tags.
Removing the composite keyword removes its derived memberships, but a sibling
or a genuinely independent parent keyword still supplies its own membership.

There is no lossy prefix-collapse migration. Older files may already contain
both a parent keyword and a longer composite keyword; even their source and
confidence cannot prove whether the parent was generated or intentionally
entered. Every serialized value therefore remains an explicit, editable tag.
Deleting an explicitly stored parent does not break searching for descendants:
their parent memberships are derived independently. Fresh imports and restarts
preserve all these values. An explicit Refresh reconciles stale expanded cache
rows to a portable `plib:TagMetadata` packet containing only the composite
value, without rewriting the file. Without such authoritative provenance,
ambiguous old cache rows are retained rather than guessed away.

To deliberately clean old prefix keywords, use **Settings > Library > Metadata
maintenance > Collapse redundant hierarchy tags...**. After confirmation, this scans indexed photos in all watched
folders and keeps only the longest explicit value in each slash-delimited branch.
For example, `Auto`, `Auto/animal`, and `Auto/animal/dog` become
`Auto/animal/dog`. Sibling branches, unrelated tags, and the retained tags'
portable provenance are preserved. This explicit operation removes matching
prefixes regardless of their source, including intentionally entered parents;
it is not an automatic migration and should only be used on folders you want
cleaned.

The explicit cleanup also handles older automatic tagging that wrote expanded
tag rows only to SQLite, leaving no keywords or tag provenance in the photo.
When no portable provenance packet exists, it combines legacy cached tags with
file keywords, collapses prefixes, and writes the retained values and their
sources/confidence portably before reconciling the index. Existing portable
provenance remains authoritative: stale expanded cache rows are repaired even
when the portable tag set is already clean, without resurrecting obsolete
cached values. The completion report distinguishes metadata writes from cache
reconciliations; a zero metadata-write count does not mean stale cache repair
was skipped.

Each changed photo and its existing `.xmp` are copied before writing into a
unique folder under `%LOCALAPPDATA%\PhotoLibrarian\TagCleanupBackups`. The result
shows the backup location and per-file errors. Backups remain for manual
recovery; copy the original photo and XMP from its backup folder back together,
then Refresh to reconcile the index. A newly created cleanup sidecar must be
removed when restoring a photo that originally had no sidecar. Each folder
also includes `original-path.txt` and a portable schema-1 `tag-cache.json`
snapshot of the original cached tag assignments, source/confidence, and scan
binding. For cache-only legacy tags, restoring the photo alone cannot recover
those tags; keep this snapshot for recovery. Missing,
unreadable, reparse-point, or pending-metadata-export files are not rewritten.
Successful changes are portable and the index is reconciled only after file
persistence. Repeating cleanup is a no-op once the prefix keywords are gone.

While cleanup runs, Settings shows a progress bar, the number of photos checked
out of the total, rewritten/reconciled/issue counts, and the current file. Only
photos that need changes are fully hashed and backed up, so already-clean photos
are skipped quickly. **Cancel** stops between photos; a photo whose metadata was
already written is always reindexed first, and running cleanup again resumes
safely. Watched-folder change processing is paused during cleanup so the
watcher does not lock and reindex each rewritten photo a second time; held
notifications for photos cleanup already reindexed are dropped only when the
photo and its sidecars still match the indexed metadata stamp. Everything else
is processed when cleanup ends.

Tag writes use per-photo sidecars: a JPEG/TIFF/PNG whose embedded write falls
back to XMP uses `photo.ext.xmp`, so a RAW companion's `photo.xmp` is never read
or rewritten for the JPEG. Each issue includes the Windows error type and
HRESULT even when Windows provides no message; all issues are written to the
PhotoLibrarian log and the first ones are listed in Settings.

Temporary-library tests use deterministic fake inference, real SQLite and generated
images to assert inference-call counts across restarts, metadata/pixel edits,
model/pipeline/settings changes, cancellation, persistence failures, watched scope
and offline storage. A 100-photo synthetic scoped-startup fixture reports elapsed
time but is not a representative camera-library performance benchmark.

### Tag sidecar naming and fallback warnings

JPEG sidecars are a last-resort write fallback, not the normal tag storage
location. The embedded writer first tries WIC's in-place encoder, then its
transcode encoder for supported failures. A legacy UTF-8 byte-order mark
(`EF BB BF`) before the JPEG XMP packet can make WIC reject in-place encoder
creation with `0x80070057`, before any metadata property is set. This is an
encoding compatibility problem, not evidence of a malformed tag or broken XML.
The existing compatibility recovery removes that external preamble in memory
and retries the embedded write; it does not remove the legitimate byte-order
mark inside `<?xpacket begin="..."?>`. Older PhotoLibrarian XMP serialization
could emit the external preamble; current embedded serializers omit it.

Read-only analysis and write experiments on an authorized copy of the #183
JPEG confirmed this exact failure at encoder creation. The current embedded
tag writer succeeds without a sidecar, preserving all original XMP properties,
the ICC profile and decoded pixels. The file does not establish which program
originally emitted the preamble. The malformed-XMP fixtures below exercise a
different, genuine last-resort failure; they do not describe the affected JPEG.
The existing compatibility recovery predates this PR.

When Windows cannot rewrite a JPEG, TIFF or PNG's existing embedded metadata
(for example malformed or unsupported XMP, reported as `0x80070057` "Value does
not fall within the expected range"), the photo is left byte-for-byte unchanged
and tags are written to a per-file sidecar named `photo.jpg.xmp`. Other formats
(RAW, HEIC, video) keep `photo.xmp`. A legacy `photo.xmp` is still read and
updated for a JPEG/TIFF/PNG only when no other supported media file shares its
stem; in a RAW+JPEG pair (`photo.cr3` + `photo.jpg`) the shared `photo.xmp`
belongs to the RAW file, matching the sidecar-migration ambiguity rule. This
prevents the two companions from overwriting each other's tag provenance, which
previously re-queued tagging and repeated the fallback warning on every launch.

Rating, flag, caption, capture date and GPS fallbacks follow the same ownership
rule, resolved per property by `MetadataSidecarLocator`. A photo keeps updating
whichever sidecar already holds that value. A lone JPEG/TIFF/PNG otherwise keeps
the legacy `photo.xmp`. When another media file shares the stem, the JPEG/PNG
value goes to `photo.jpg.xmp` and the RAW file keeps `photo.xmp`, including
any unrelated editor settings already in it. Values a JPEG previously wrote into
a shared `photo.xmp` are treated as the RAW file's and are no longer shown on
the JPEG. A sidecar that exists but cannot be parsed is reported as a write
failure and left unchanged instead of being replaced.

The banner appears once when the fallback first happens, naming the sidecar and
the reason; it does not diagnose corruption from an HRESULT alone.
The failing encoder tier and operation, property keys (not their contents),
failure type, HRESULT, normalization attempt and sidecar path are written to
`PhotoLibrarian.log`. Edits remain portable in the sidecar, so subsequent
launches do not repeat the write or the warning. If the sidecar itself cannot be
written, tagging stays pending and is retried later without losing manual tags.

## Person picture portability

Choosing a person's picture now saves the selection in that photo's
PhotoLibrarian XMP face-review metadata before changing the cache. Choosing a
different picture also clears the previous file's selection, with the existing
metadata batch backup/rollback behavior. Import locates the selected face by its
portable region metadata rather than copying SQLite IDs. A fresh database can
therefore restore the choice after the photos and sidecars move.

Older face-review packets without this property remain readable. Their absence
does not clear an existing cached choice. Index maintenance does not migrate
old development-only picture choices; reselecting a picture writes it portably.

## Pre-release persistence-contract audit

The app has not shipped a release. Compatibility with old development caches
must not turn SQLite into an authority or prevent stale-entry cleanup. No
historical cache backfill/export is required by this repair feature. Any current
writer that saves a unique user decision only in SQLite is a persistence bug
to fix at that writer, not a reason to retain invalid paths.

| Field identified in earlier development code | Portable persistence requirement / status |
|---|---|
| Automatic tag values, `tags.source`, `tags.confidence` | Ordinary keywords alone cannot recover provenance. PR #152 adds a versioned `plib:TagMetadata` snapshot and fresh-cache import, covering selected review and background writes. It is not part of this standalone branch. |
| `images.auto_tag_scan_version` | PR #152 carries it in the same portable snapshot; otherwise this is derived scan state, not evidence that the old value was recovered. |
| `persons.representative_face_region_id` | This PR persists new/reselected person-picture choices through portable face metadata and restores the chosen face without copying database IDs. |
| `images.face_metadata_export_required` | This is export-work status, not portable library content. Explicit face-review actions write metadata first. Derived recognition data is regenerable; pending exports for available files are reported/skipped by maintenance to keep it read-only toward photos. |

This Settings command repairs the existing index rather than providing a
drop-and-recreate operation. The standalone branch must not claim tag
provenance round trips until the #152 persistence path is integrated. That
integration requirement does not justify keeping verified-invalid entries.
No live library migration or maintenance was used for development or tests.

## Combined tag-metadata integration evidence

The selected-tag worker verified an isolated combination of these exact refs:

- PR #151: `74661d1d83c953bde66a23c7aa64444ebc5ffbe5`
- PR #152: `caa071e58f733a015298fc57effd3a50677290db`
- Local integration merge: `811135024b8eefca64a322f65bf695b098257672`

`SelectedTagRelocationIntegrationTests.Reconcile_RefreshesChangedSelectedTagSnapshotAndFreshCacheAfterMove`
applies selected-photo tags, revises only their XMP snapshot to source
`Imported`, confidence `0.76`, and scan version `relocated-scan-v2`, then moves
the unchanged JPEG and its separate tag sidecar. In that combination,
`ReconcileAsync` repairs the unique-hash move and imports the revised snapshot
in the **same pass**, preserving the original image ID and manual family tag.
Indexing the moved files into a fresh cache restores that provenance as well.

The focused combined run passed **44 tests, zero failures, zero skipped**:

```powershell
dotnet run --project src\PhotoLibrarian.Tests\PhotoLibrarian.Tests.csproj -p:Platform=x64 --no-build -- -class PhotoLibrarian.Tests.SelectedTagRelocationIntegrationTests -class PhotoLibrarian.Tests.LibraryIndexMaintenanceServiceTests -class PhotoLibrarian.Tests.LibraryIndexingServiceTests -class PhotoLibrarian.Tests.AutoTagReviewViewModelTests -class PhotoLibrarian.Tests.BackgroundAutoTagPortabilityTests -class PhotoLibrarian.Tests.AutoTagRepositoryTests -class PhotoLibrarian.Tests.BatchTagProcessorTests -class PhotoLibrarian.Tests.RecognitionPipelineTests
```

That run also covers background tag-writing round trips, metadata-write
failure/retry, and newer-sidecar races in separate tests. The relocation
scenario itself exercises **selected review**, not background-tag relocation.
It does not export historical development-cache values. Those values do not
block verified-missing cleanup in this pre-release app.

The combined-only test requires both PR heads and is deliberately not compiled
into either standalone PR. Its patch and results are preserved as
`files/selected-tag-relocation-integration.patch` and
`files/selected-tag-relocation-integration-results.txt` in the selected-tag
session's artifacts (session `d838d0e6-1eb8-4af4-ac1c-8df94733ecc3`).
These are local session artifacts, not public downloadable links; apply the
patch only to the combined refs when reproducing. No live library was used.
