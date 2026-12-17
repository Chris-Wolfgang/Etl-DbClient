type: internal

Simplify the multi-row INSERT template scan: drop bounds checks and an escaped-quote branch that could never change the result, since the VALUES template is already validated to end with `)`.
