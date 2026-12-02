---
id: TASK-95
title: Let the shipped binary name its own version and the commit it came from
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T08:38:00Z'
updated_date: '2026-12-02T12:30:00Z'
labels:
  - release
  - cli
milestone: m-9
dependencies: []
priority: medium
ordinal: 94000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A release executable should identify the exact release tag and Git revision used to build it. Development and source archive builds need an honest identity when a release tag or revision is unavailable.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The CLI prints a version and the commit the binary was built from, from a build-time stamp, with no runtime reflection and no warning under TreatWarningsAsErrors.
- [x] #2 The stamp comes from the tag or checked-out commit in the same workflow that builds and publishes, so a published binary and a tag can be matched by running the binary.
- [x] #3 SPEC names the surface, and one pin shows a built binary's reported commit matching what the run recorded for that artifact.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Generate CLI-only version and revision constants before compilation after the SDK supplies SourceRevisionId. A development checkout reports its commit; a source archive without Git reports unknown. Require valid preflight tag and an observed revision for releases. Independently compare the extracted Linux and Windows executables' actual output to the release job's recorded tag and commit before upload. Cover repeated builds, dev and archive output and mismatches without creating a release. Keep the Native AOT build warning-free and document the command.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [version and revision stamp](https://github.com/ArborealML/Inference-Router/pull/218) identifies Linux and Windows release archives before upload. The [hosted native build](https://github.com/ArborealML/Inference-Router/actions/runs/46876022670) compared the Linux executable directly against its checkout SHA. The [hosted package rehearsal](https://github.com/ArborealML/Inference-Router/actions/runs/46880436653) extracted and ran both release-format binaries on their respective platforms. Each reported v0.0.0-identity-fixture at 0ffb4156. Independently downloaded archives matched the hosted artifact digests and archive sidecars: Linux 17939439 bytes, Windows 17063294 bytes. The downloaded Linux binary repeated the expected report. Deliberately mismatched identifiers failed in prior controls. Locally built and installed Native AOT also reported the exact published source revision. No public software tag was issued for this qualification.
<!-- SECTION:NOTES:END -->
