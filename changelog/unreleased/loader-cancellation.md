type: fix

Cancelling a load now rolls back its own transaction at once instead of logging a failed rollback, and a cancellation that the provider reports as its own exception (SqlClient does) surfaces as `OperationCanceledException` instead of a skipped row or, from `DbSchemaValidator.ValidateAsync`, a missing table.
