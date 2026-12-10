## [0.4.0] - 2026-12-19

### Added

- `DownloadLabelToAsync` and `DownloadBatchLabelsToAsync` stream a label body
  into a destination stream and return a `LabelDownload` with the file name and
  the declared media type. The label host allowlist and the magic prefix check
  run before the first byte, the fixed 4 MiB label limit is enforced while the
  body arrives, and a destination failure is reported as
  `BalikobotError.Write` with the original exception in `InnerException`.
- The `LabelDownload` type and the `BalikobotError.Write` member.

### Changed

- `DownloadLabelAsync` and `DownloadBatchLabelsAsync` keep their signatures and
  read the body through the streaming path into an owned buffer.

## [0.3.1] - 2026-12-08

### Changed

- The README and the branch path helper document that `ZIPCODES` is not
  implemented. Balíkobot retires the method for all carriers on 2027-02-01;
  branch and postal-code data continues to come from `BRANCHES`.

## [0.3.0] - 2026-12-01

### Added

- `CarrierCode.DSV` for the `/dsv/*` URL set that replaces `/dbschenker/*`
  on 2027-09-18. `CarrierCode.DBSCHENKER` is a deprecated alias, and
  `CarrierCode.Parse("dbschenker")` normalizes to `dsv`.
- README notes for the Pošta bez hranic offer from 2027-01-01.

### Changed

- `ResolveBranchId` returns the stored branch ID for Česká pošta service `10`;
  the other Česká pošta services and Slovenská pošta keep the branch ZIP.

## [0.2.1] - 2026-11-16

### Fixed

- `AddPackageAsync` reports a matching package's `carrier_error` as
  `BalikobotError.CarrierOutage`, including in HTTP error responses.
  `RequiresReconciliation` covers it, so reconcile with `OverviewAsync`
  before another attempt.
- `OverviewAsync` requires an explicit package array. A missing or null array
  reports `BalikobotError.InvalidResponse` instead of an empty list.

## [0.2.0] - 2026-10-13

### Added

- Batch label export through `DownloadBatchLabelsAsync`. It requests fresh
  labels for 1 to 1000 package ids, follows the returned label URL and
  validates the body. A single package id returns a PDF or ZPL body; several
  package ids return a ZIP archive.
- Typed tracking webhook parsing through `TrackingNotification` and
  `ParseTrackingNotifications`. The parser accepts a single status-change
  object or an array of objects and rejects malformed input with
  `BalikobotError.InvalidResponse`.

## 0.1.1

- Documentation and internal cleanup.

## 0.1.0

- Parity port of balikobot-go v0.2.0.
- The `BalikobotError` classifications.
- The typed carrier, currency and country codes.
- The account mode with the WHOAMI check and the five-minute cache.
- The JSON and label response limits.
- The label host allowlist.
