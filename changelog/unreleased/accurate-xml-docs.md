type: docs

Correct XML docs that named a `DbLoader` parameter-dictionary constructor that does not exist, and that misdescribed which columns a generated INSERT leaves out and what `ValidateSchemaOnStart` checks. The `MaxErrorCount` exception now says the count was reached, not exceeded: the load stops on the Nth failure, as documented.
