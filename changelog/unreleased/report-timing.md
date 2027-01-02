type: fix

`DbReport` now fills the inherited `StartedAt` and `Elapsed`, so `ItemsPerSecond` and `EstimatedRemaining` report real values instead of 0 and `null`.
