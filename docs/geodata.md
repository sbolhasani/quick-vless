# GeoData

The management app stages GeoData at startup and checks for updates daily using
its existing BackgroundService. Failed downloads retry after an hour. No host
Python, additional scheduler or Go toolchain is required. The app uses the
existing .NET HTTP client and Google.Protobuf runtime with the pinned Xray
GeoData schema.

The five files come from a single Chocolate4U release-branch commit and a
single XTLS release. The downloader verifies published SHA256 checksums,
decodes DAT entries and stages immutable files plus ready.json in the shared
routing directory. Unchanged upstream revisions are skipped after verifying
the active generation. A pending candidate is retained until runtime
acceptance; the existing runtime transaction owns activation and rollback.

The app stages independently of Routing activation on deployed profile-mode
instances. The Xray mount is read-only; only the app writes GeoData. Existing
active and ready manifests remain compatible. Upgrades remove the old GeoData
cron entry; ordinary app/image updates continue via the original updater.

Real upstream data, source licenses, peak memory, activation/rollback and
generation cleanup still require release validation.
