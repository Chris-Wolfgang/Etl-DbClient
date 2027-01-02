type: fix

Command parameters are bound the same way on every path. Adding an `EtlParameter` or `DbParameter` to the dictionary no longer turns off list expansion, `DbString` and type handlers for the other entries; a `DbParameter` can be used for the count query and for repeated runs on providers that reject a parameter that is still in another command; and a null loaded with `InsertBatchSize` above 1 or under Native AOT is sent with the type of its property, so a null `byte[]` no longer fails on SQL Server.
