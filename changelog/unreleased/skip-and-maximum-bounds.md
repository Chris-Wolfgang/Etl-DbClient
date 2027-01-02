type: fix

`SkipItemCount` and `MaximumItemCount` now bound what is read, not only what is produced. `DbExtractor` stops reading at the limit and no longer maps the rows it skips, so a bad row outside the requested range neither fails the extract nor counts as an error, and it uses up one skip slot like any other row. `DbLoader` no longer pulls one item past the limit from its source.
