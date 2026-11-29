---
id: decision-84
title: Configure managed operation timeouts per host
date: '2026-11-28'
status: accepted
---

## Context

Hosts vary in model load and response times. A fixed managed operation timeout can cut off a healthy peer while extending that value everywhere also changes faster peers.

## Decision

The operator configures the managed operation timeout per host. The router uses the selected host's setting for activation and inference, including tuning requests to that host. The manager enforces the same host policy. Earlier request deadlines and explicit cancellation still take precedence. Changing a host timeout cannot extend an issued operation.

## Consequences

Provide a documented default for existing configurations, an example with different values on two hosts, and coverage for a configured duration longer than the former global limit. Track implementation under TASK-232.
