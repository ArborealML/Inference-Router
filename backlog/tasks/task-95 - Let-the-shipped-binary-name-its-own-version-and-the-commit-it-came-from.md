---
id: TASK-95
title: Let the shipped binary name its own version and the commit it came from
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T08:38:00Z'
updated_date: '2026-12-02T12:12:00Z'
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
- [ ] #1 The CLI prints a version and the commit the binary was built from, from a build-time stamp, with no runtime reflection and no warning under TreatWarningsAsErrors.
- [ ] #2 The stamp comes from the tag or checked-out commit in the same workflow that builds and publishes, so a published binary and a tag can be matched by running the binary.
- [ ] #3 SPEC names the surface, and one pin shows a built binary's reported commit matching what the run recorded for that artifact.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Generate CLI-only version and revision constants before compilation after the SDK supplies SourceRevisionId. A development checkout reports its commit; a source archive without Git reports unknown. Require valid preflight tag and an observed revision for releases. Independently compare the extracted Linux and Windows executables' actual output to the release job's recorded tag and commit before upload. Cover repeated builds, dev and archive output and mismatches without creating a release. Keep the Native AOT build warning-free and document the command.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Wake: TASK-269 repairs the [release smoke failure](https://github.com/ArborealML/Inference-Router/actions/runs/46878606423). Both native builds passed. After reporting healthy, both failed their first chat at thirty seconds and correctly withheld both archives. The [replacement run](https://github.com/ArborealML/Inference-Router/actions/runs/46880436653) uses the corrected sample. Compare its downloaded packages against their source and version record. The [version command](https://github.com/ArborealML/Inference-Router/pull/218) merged. The installed running Linux executable reported its published source commit; the [CI build](https://github.com/ArborealML/Inference-Router/actions/runs/46876022670) independently matched its own checkout. No production release tag is needed for the rehearsal.
<!-- SECTION:NOTES:END -->
