# Deferred structured logging

Use the generated logger extensions when a log has arguments:

```csharp
logger.LogTraceDeferred("Read {Path} at {Offset:X}", $"{DecodePath(raw)}{offset}");
logger.LogDebugDeferred(exception, "Failure at {Path}", $"{path}");
```

The interpolation is an **argument list**, not the message. Keep the message
and its property names, formats and alignment in the original structured
logging template. Each interpolation hole contributes one argument, in order.
The generated handler intentionally does not accept literal text, alignment or
format specifiers in the argument list. A disabled level skips the holes and
allocates no argument array or boxed values. An enabled level forwards the
original template and values to `Microsoft.Extensions.Logging`, preserving
structured properties and exceptions. Plain constant messages can use the
ordinary `Log*` methods.

Do not put required side effects inside log arguments. Use one explicit guard
only when logging requires multiple statements (for example, a before/after
snapshot or assembling a syscall trace). `LoggerMessage` and interpolated
strings converted to `string` alone do not defer argument evaluation.
