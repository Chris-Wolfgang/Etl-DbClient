type: fix

In `RowErrorHandling.Skip`, a load whose transaction PostgreSQL or CockroachDB has aborted (SQLSTATE 25P02) now stops with an `InvalidOperationException` on .NET Framework, .NET Core 3.1 and other .NET Standard 2.0 consumers too. Before, every later row was reported as failed there and nothing was committed.
