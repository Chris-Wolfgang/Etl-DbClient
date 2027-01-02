type: fix

SQL text is no longer misread when it holds literals or comments: `InsertBatchSize` above 1 accepts a statement with the word `VALUES` in a string literal, a quoted identifier or a comment, and the default count query and server-side paging work on a query that ends in a `--` comment.
