---
id: decision-85
title: Require user on and off controls for Pi sensitivity
date: '2026-11-29T04:19:00Z'
status: accepted
---

## Context

Separate commercial accounting tests can run on an authorized conversation with a fixed sensitivity level. The installed Pi client also has to let a person change the sensitivity of their conversation.

## Decision

Pi users can run `/sensitive on` and `/sensitive off`. An agent can escalate to sensitive. A user issuing the Pi slash command authorizes lowering for the current conversation. An enrolled conversation uses its group and current revision. Ordinary sessions default to off. The effective setting is binary for users and peer extensions. A protected conversation whose authority cannot confirm a safe release continues to protect its data. Pi displays the effective state after durable confirmation. The existing `/sensitivity` spelling stays compatible.

## Consequences

Qualify both settings through the installed command, denial through the agent tool, and persistence after reopening. Independent commercial qualification on a fixed root can proceed under decision-83. Completing the privacy milestone requires the working human controls. TASK-208 and TASK-209 own that proof.
