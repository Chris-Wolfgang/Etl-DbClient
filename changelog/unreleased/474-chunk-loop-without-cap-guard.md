type: internal

Drop the chunked auto-transaction loop's `MaximumItemCount` guard: once the cap is reached the next chunk's fill limit is 0, so the loop already ends on the empty chunk without reading the source.
