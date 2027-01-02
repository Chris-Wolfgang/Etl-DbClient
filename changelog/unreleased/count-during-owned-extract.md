type: fix

Calling `DbExtractor.CountAsync` while an extract is running on an owned connection (the `DbProviderFactory` constructor) no longer leaks the connection the extract is reading from.
