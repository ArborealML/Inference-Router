# Installed router dispatch qualification

On 28 November 2026 the executable owning the installed AIR listening socket had the same SHA-256 as the installed CLI. The saved serving configuration and the generated and installed Pi extension entries were hashed separately. The installed extension differed from the tracked bundle. The private receipt retains the digests and the original capture data.

An isolated instance of that executable and the Native AOT executable from [the subscription integration](https://github.com/ArborealML/Inference-Router/pull/118) received the same buffered chat requests. Each instance used fresh loopback listeners, two capture backends, a one-request engine limit, fixed loaded rosters and disabled model switching. One backend was configured as local and the other as remote. One model appeared on both backends and each had another model exclusive to it. The first backend held its response until the test recorded the second backend's request or observed the queue during the hold.

| Request while the first response was held | Installed executable | Integration executable |
| --- | --- | --- |
| Distinct named threads, local-only then remote-only, and the reverse direction | Arrived before release | Arrived before release |
| Distinct named threads, local-only then shared model | Alternate received it before release | Alternate received it before release |
| Distinct named threads, both requesting the shared model | Alternate received it before release | Alternate received it before release |
| Thread header omitted, different models | Queued under the shared anonymous thread | Arrived before release |
| Thread header omitted, same shared model | Queued under the shared anonymous thread | Alternate received it before release |
| Same named thread with one configured credit | Queued until release | Queued until release |
| Same named thread with two configured credits | Arrived before release | Arrived before release |

Every request completed with HTTP 200 and exactly one backend POST. With a named local request held and a second named request confirmed queued for that same engine, a third named request reached the independent remote backend before release on both builds. Neither process accumulated a measurable CPU tick over the 0.8-second blocked sample. This sample cannot exclude a transient busy loop under other conditions.

The captures reproduce the installed anonymous-thread bottleneck and distinguish it from an occupied preferred engine and a deliberately shared credit. The per-request identity behavior is specified in [the router specification](../../SPEC.md). The [provider progress tests](../../tests/Arboreal.InferenceRouter.Tests/IndependentProgressTests.cs) cover independent routes under held capacity. The historical incident's original request headers were unavailable. The installed service and live Pi sessions were left running throughout.
