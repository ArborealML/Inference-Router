---
id: decision-85
title: Require user on and off controls for Pi sensitivity
date: '2026-11-29T04:19:00Z'
status: accepted
---

## Context

Separate commercial accounting tests can run on an authorized conversation with a fixed sensitivity level. The installed Pi client also has to let a person change the sensitivity of their conversation.

## Decision

Pi users can run `/sensitive on` and `/sensitive off`. An agent can escalate to sensitive. Only independent human authority can approve lowering for the exact conversation group and current revision. Pi displays the effective state after durable confirmation. The existing `/sensitivity` spelling stays compatible.

## Consequences

Qualify human on/off through the installed command, agent denial through the real protected listener, and inherited group state after reopening. Independent commercial qualification on a fixed root can proceed under decision-83. Completing the privacy milestone requires the working human controls. TASK-208 and TASK-209 own that proof.
