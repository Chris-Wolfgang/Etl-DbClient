type: fix

Row mapping behaves the same on the JIT and under Native AOT in more cases. A positional record with `[property: Column("...")]` can now be extracted on both. Under AOT, a property setter or constructor that throws is reported as a `DataException`, so `ErrorPolicy` can skip the row, and `DbClientOptions.StrictColumnMapping` only applies to types with a `[Column]` attribute, as documented.
