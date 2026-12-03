# Validation: principles and design

> Binding design for every rule that decides whether an input is acceptable: API request
> bodies, and the configuration records the launcher persists. One rule vocabulary
> (data annotations and `IValidatableObject`), one engine (the `Microsoft.Extensions.Validation`
> source generator), reached through one call path per input source.

## 1. Decisions

- **One engine.** Request DTOs and configuration records are validated by the same
  source-generated engine. The reflection-based `System.ComponentModel.DataAnnotations.Validator`
  is not used: it is annotated `RequiresUnreferencedCode`, and a type the trimmer did not root
  passes validation silently.
- **Null and absence are declared, not ruled.** A request record's constructor signature is
  its contract: a parameter without a default is mandatory, a non-nullable parameter refuses
  JSON `null`, a default fills an absent member. `[Required]` is not used on request records.
- **A rule on one member is an attribute on that member.** `IValidatableObject` is reserved
  for a rule that spans members, for the shape of a dynamic body, and for a domain rule no
  attribute expresses. Member rules are reported first: a record's `IValidatableObject`
  rules are evaluated only once every member rule passed.
- **Core obtains validation by injection.** Every Core component that validates takes
  `FlintValidation` as a required dependency. There is no lazily created default.
- **A write that breaks a rule is refused; an inherited violation is not a write's doing.**
  A write is refused when its candidate carries a rule violation the current record does
  not, the exception naming only the introduced failures. A violation that arrived with the
  loaded or reloaded record stays advisory — kept and warned, below — and leaves the record
  writable: refusing on it would lock every kept-but-violating record against all later
  writes, the repair write and the uuid write of instance discovery included. Configuration
  that is loaded or reloaded with a rule violation is kept, and the violation is logged as
  a warning.
- **One request error code.** Every rule failure and every JSON binding failure is
  `invalid_request`, with the failures grouped per member. The rule-specific codes
  (`invalid_body`, `invalid_mode`, `unknown_provider`, …) are retired.
- **Legacy import maps unparsable values to unset.** An imported value that cannot be read
  leaves the member at its default; it is never coerced to `0`, `""` or `false`.
- **Rules are pure functions of the value.** A rule reads the object graph it is declared on
  and nothing else. It never resolves a service, takes a lock or touches the file system.

## 2. The boundary between parsing, validation and checks

Three different questions are often all called "validation". They have different owners.

| Question | Example | Owner | Failure surfaces as |
|---|---|---|---|
| Is this string a value of type T? | `"net.minecraftforge:forge:1.21.4"` is a maven coordinate | The type: constructor, `Parse`, `TryParse`, JSON converter | binding failure (HTTP), `JsonException` (file), `IsValid == false` (value type) |
| Is this value of type T acceptable here? | port between 0 and 65535; `server` and `world` not both set | data annotations on the request record or configuration record | `invalid_request` envelope, `ValidationFailedException` |
| Does the environment allow it? | instance exists, account known, task still running, directory readable | the handler or the task | `*_not_found`, `409`, operational errors |

Parsing is never expressed as rules: a regular expression that repeats a grammar drifts from
the parser it copies, and the engine cannot produce the parsed parts. Validation never converts
types. Environment checks stay in the code that owns the state.

### 2.1 Types that classify at construction

`GradleSpecifier` and the enum-like types of `ModIndex` parse in their constructor, never
throw, keep the original text and expose `IsValid`. This is parsing, and it stays where it is.
What moves is the decision about an invalid instance: on read paths the consumer keeps
deciding by context (attach a problem, skip the entry, fail the document); at a request
boundary a single DTO rule takes that decision, and the handler no longer tests `IsValid`.

Argument guards that protect against programming mistakes (`ArgumentException.ThrowIfNull`
and the like) are not validation and are not affected.

### 2.2 String parsers by shape

| Shape | Examples | On unparsable input | Where it is allowed |
|---|---|---|---|
| validity flag | `GradleSpecifier`, `ModIndex` `FromString` | no throw; `IsValid` is false; original text kept | anywhere |
| lenient coercion | `MinecraftTarget.Parse` (parity with Minecraft's own parser), `Variant`, the `QtCoercing*` converters, `ParseDownloadType` returning `Unknown` | silently a default or `Unknown` | read-compatibility paths only: Prism migration, game files, external APIs whose tolerance is documented |
| strict | `MetaJsonFormat`, `MojangJson`, `ModrinthRequire`, `PackManifest` | `JsonException` or `MetaParseException` | deserialization; never turned into a validation result |

Lenient coercion exists to keep reading formats the launcher does not own. It is never applied
to a Flint API request: there a wrong type is a binding failure.

At a request boundary a string input is placed by channel:

- **Route and query parameters** bind to the domain type. Minimal APIs bind a type that
  offers `TryParse`, and a failed parse is a binding failure.
- **JSON body members** are the domain type when a converter exists (`AbsolutePathJsonConverter`
  is the precedent); otherwise the member stays a string and carries a rule asserting that it
  parses, so the handler's `Parse` has no failure branch left.

## 3. Engine constraints the design rests on

These are properties of the pinned SDK, not choices. Code that ignores them fails at run
time, not at build time.

- The source generator runs for the assembly that calls `AddValidation()`. Request types are
  discovered from endpoint handler signatures, including types declared in another assembly;
  every other root carries `[ValidatableType]`. A class library needs the
  `Microsoft.Extensions.Validation` package for its own call; the Web SDK ships the generator.
- A type without metadata is not validated, and nothing reports it.
- The validation filter runs before endpoint filters. An authentication endpoint filter
  therefore runs after request validation.
- A failed validation is written through `IProblemDetailsService`. Without a registered
  service the failure cannot be written and the response is a 500.
- JSON binding failures reach the same service, keyed by JSON path (`$.name`). An absent or
  `null` body is a bare 400.
- `RespectNullableAnnotations` and `RespectRequiredConstructorParameters` do nothing until
  they are enabled on the serializer options; the HTTP JSON options enable both (section
  5.1). The `required` modifier is honored regardless.
- Both options also apply while a response is written: a non-nullable response member that is
  `null` at run time fails the write instead of emitting `"member": null`.
- `[AllowedValues]` fails on `null`; `[Range]`, `[RegularExpression]` and `[StringLength]` pass.
- `[Range(Type, string, string)]`, `[MinLength]`, `[MaxLength]` and `[Length]` carry
  `RequiresUnreferencedCode`. The warning surfaces only at `dotnet publish`: a plain build
  with `PublishAot` shows none. CI therefore publishes with `-warnaserror` instead of
  building.
- A `null` element of a collection is refused by nothing else: the source-generated JSON
  metadata carries no element nullability, so the binder accepts one, and the engine skips a
  `null` element instead of ruling it. `NotNullElementsAttribute` is the rule that refuses
  it. An element's own rules run and are keyed with its index (`items[0].count`).
- Class-level validation (`IValidatableObject`) runs only when every member rule passed.
- The generator walks every handler parameter's type as a request graph; it has no binding
  metadata of its own. A service parameter therefore declares `[FromServices]`, which
  excludes it: the run-time inference binds the service either way, but only the attribute
  stops the walk.
- A member attribute's `IsValid` receives a `null` member value and decides it itself:
  `NotBlankAttribute` fails it, `OneOfAttribute` passes it.
- Under `PublishAot` the request delegate generator does not compile an `[AsParameters]`
  positional record that has a nullable reference parameter. A route or query parameter
  record therefore declares every optional member non-nullable with a default, the way a
  body does (section 5.1).
- A route or query parameter that fails to bind is a bare 400: an absent parameter without
  a default, or a value its declared type cannot parse.

## 4. Core

### 4.1 Service and types

| Type | Namespace | Role |
|---|---|---|
| `FlintValidation` | `FlintLauncher.Core.Validation` | singleton; `Validate<T>(T value)` runs the rules of the object graph. A type without metadata is a programming error and throws |
| `ValidationOutcome` | `FlintLauncher.Core.Validation` | `Succeeded`, `Failures`, `ThrowIfFailed()` |
| `ValidationFailure` | `FlintLauncher.Core.Validation` | `Member` (camelCase path) and `Message` |
| `ValidationFailedException` | `FlintLauncher.Core.Validation` | carries the failures; thrown by `ThrowIfFailed()` |
| `OneOfAttribute` | `FlintLauncher.Core.Validation` | enum-like rule that passes on `null`. `Trim`, `IgnoreCase` and `AllowEmpty` follow the consumer's matching; on a sequence other than a string every element must be one of the set |
| `NotBlankAttribute` | `FlintLauncher.Core.Validation` | string rule that fails `null`, empty and whitespace-only; for the non-nullable members of request records |
| `AbsoluteUrlAttribute` | `FlintLauncher.Core.Validation` | URL rule over a declared scheme set; `AllowEmpty` declares a blank value unset, `Trim` follows the consumer's parse |
| `NotNullElementsAttribute` | `FlintLauncher.Core.Validation` | collection rule that passes on `null`: no element is `null` |
| `MinElementsAttribute` | `FlintLauncher.Core.Validation` | collection rule that passes on `null`: at least `Minimum` elements |
| `AddFlintValidation` | `FlintLauncher.Core.Validation` | extension on `IServiceCollection`: the assembly's `AddValidation()` call, and the `FlintValidation` registration |

`ValidationOutcome` and `ValidationFailure` are Flint types: consumers and the error envelope
never see `Microsoft.Extensions.Validation` types.

### 4.2 Rule authoring on configuration records

- `[ValidatableType]` roots: `FlintConfigFile` (the user layer) and `InstanceConfigFile` (the
  instance layer). The domain records nested under them receive metadata automatically.
- Every scalar of a layer record is nullable: `null` means "not set at this layer". Rules on
  these records pass on `null` and bind a value only when one is set. Enum-like members use
  `OneOfAttribute`; `[AllowedValues]` does not fit.
- A cross-member rule (`IValidatableObject`) is declared on the resolved user layer only. The
  instance layer is a raw layer and cannot see the values it inherits; the one rule that
  spans its inherited and its own members — the memory pair — is applied by
  `InstanceConfigStore` over the pair the layer decides (section 4.3).
- `[Range]` uses the `int` or `double` overload; a collection length rule is
  `MinElementsAttribute`.

The minimum rule set, to be completed against the limits the original UI enforced:

| Member | Rule |
|---|---|
| `Memory.MinMemAlloc`, `Memory.MaxMemAlloc` | 8 to 1048576 MiB, and the maximum not below the minimum |
| `Proxy.ProxyPort` | 0 to 65535 |
| `Proxy.ProxyType` | `Default`, `None`, `HTTP`, `SOCKS5` |
| `Launcher.NumberOfConcurrentTasks`, `Launcher.NumberOfConcurrentDownloads` | at least 1 |
| `Window.MinecraftWinWidth`, `Window.MinecraftWinHeight` | at least 1 |

One row is deliberately looser than the limit the original UI enforced:

- `Default` is in the ProxyType set: it selects the system proxy configuration — the
  consumer's fall-through — which a three-value set would refuse at the write.

The memory pair's maximum-not-below-minimum rule is the cross-member rule on the resolved
user layer. It decides over resolved values, so it never compares a side that is unset at
the layer. A file that already carries the reversed pair is kept on load like any other
violation (section 1), and the launch pipeline still emits the flags swapped for it
(upstream parity).

The instance layer decides the pair the game is launched with, so the same rule reaches it:
`InstanceConfigStore` runs it over the pair the layer decides — an instance member when the
layer sets it, else the user layer's — and reports the failure on the instance layer's own
member path (`launch.memory.maxMemAlloc`). A minimum above the inherited maximum is refused
therefore, and a write may settle both sides at once where setting them one after the other
would pass through a reversed pair. The rule runs for a layer that sets a side: a layer that
sets neither decides no pair, and the member rules are not re-run over an inherited value —
a violation there is the user layer's and is warned by its own store. A writer that cannot
settle both sides follows the same line: a Flame pack whose recommended memory sits below
the inherited minimum leaves the instance on the global pair.

The reverse direction is not checked. A user-layer write is ruled against the user layer
alone, so it can move one side past an instance's own side and leave that instance with a
reversed pair; the instance store reports it the next time it loads, and the launch
pipeline emits the flags swapped for it.

### 4.3 Consumers

| Consumer | Change | Behavior |
|---|---|---|
| `InstanceEnvironment` | gains `FlintValidation Validation` and `ILoggerFactory LoggerFactory` | hands both to every instance-side store |
| `FlintConfigStore` | constructor takes `FlintValidation` and `ILogger<FlintConfigStore>` | `Update` validates the candidate before it is persisted and refuses the violations the write introduces (an inherited violation is not refused — it stays repairable); the constructor's load and `Reload` validate the resolved snapshot, log one warning per load and keep it |
| `InstanceConfigStore` | constructor takes `FlintValidation` and a logger, both from the environment; the environment's user-layer monitor supplies the inherited values | `Update` as above, over the layer's member rules plus the memory pair rule over the resolved pair; the constructor's load logs and keeps |
| `LauncherStateStore`, `MigrationDecisionStore`, `FileSecretStore` | none | carry no rules |

A store's write path is the only way a rule reaches persistence for the writers that go
through it — the settings endpoints, tasks, the legacy INI chain's projection onto
flint.json (one `Update` of the merged payload) and the eager instance.cfg conversion, which
writes instance.json through a store over the converted directory — so each is covered
without remembering to validate. A conversion that would break a rule does not fail the
import: section 6 decides what happens to the value.

### 4.4 Composition root

`FlintValidation` exists only through the container's options pipeline, so the core singletons
that depend on it cannot be constructed before `Build()` as they are today.

- Dependencies on container services are declared as factory registrations that resolve what
  they need from `sp`.
- The assembly statements (loading the meta cache and the instance list, attaching watchers)
  run after `Build()` on the resolved singletons, in the same order as now, inside the block
  that logs and rethrows an assembly failure.

What stays the same: the dependency order, fail-fast startup, and the startup failure log.

## 5. Web

### 5.1 Request contract

`RespectNullableAnnotations` and `RespectRequiredConstructorParameters` are enabled on the
HTTP JSON options. A request record is then read by its declaration.

| Declaration | Absent member | JSON `null` |
|---|---|---|
| `string Name` (no default) | binding failure | binding failure |
| `required string Name` | binding failure | binding failure |
| `string Mode = "normal"` | `default` | binding failure |
| `string? Group = null` | `default` | accepted |

Every optional member carries a default. An enum-like member with a natural default is
non-nullable and takes that default, so its rule only ever sees a real value; one without is
nullable and uses `OneOfAttribute`.

This is a tightening of the request contract, accepted deliberately: a member that is
mandatory by its declaration is now refused when absent, where it used to arrive as `null`.
It is enabled only after every optional member of every request record carries a default, and
after the response records are audited for non-nullable members that can be `null` at run time.

### 5.2 Pipeline

- `AddApiValidation()` on `IServiceCollection`: the assembly's `AddValidation()` call, the
  `ApiErrorService` registration, and the two serializer options.
- `AddFlintValidation()` is called as well. One registration covers one assembly: with only
  the Core call present, request types carry no metadata and their rules do not run.
- Authentication is middleware ahead of the endpoints, so a request without a token is still
  answered 401 before any rule runs.
- All service registrations precede `Build()`; the options are fixed at first resolution.

### 5.3 Error envelope

```json
{"error":{"code":"invalid_request","message":"One or more validation errors occurred.","errors":{"server.port":["The field Port must be between 0 and 65535."]}}}
```

- `ErrorResponse` gains an optional `Errors` member, omitted when absent.
- `ApiErrorService` implements `IProblemDetailsService`. A `HttpValidationProblemDetails`
  becomes the envelope; any other problem details go to the framework's default writer.
- Member keys are camelCase paths. The service normalizes what it receives: `$.name` and
  `Name` to `name`, `Items[0].Kind` to `items[0].kind`. A binding failure that names no
  member — an absent required member of the body object — keys the document root (`$`).
- `ApiJson` gains an overload that takes the failures, for a handler that caught
  `ValidationFailedException`.
- `ApiOpenApi` replaces its blanket `400` entry instead of adding one, and documents `errors`
  in the envelope schema.

### 5.4 Request record conventions

- Attributes are written `[property: …]` on positional records. A rule on one member is an
  attribute on that member; `IValidatableObject` on the record is for a rule that spans
  members, for the shape of a dynamic body, and for a domain rule no attribute expresses
  (a migration source directory, a form file part). The stock attributes that would fit do
  not: `RegularExpressionAttribute` full-matches its pattern and passes an empty string,
  `RequiredAttribute` passes a whitespace-only one, `UrlAttribute` accepts a relative URL.
- Collection rules are the two attributes of section 4.1, declared on the parameter of a
  bare-array body or on the member of a record: a bare array has no `IValidatableObject`,
  and a `List<T>` subclass that implements it is not run. String length uses
  `[StringLength]`, `[Range]` uses the `int` or `double` overload.
- A URL rule is `AbsoluteUrlAttribute`. The scheme set follows what the value feeds: the
  import source accepts `http`, `https` and `file` and is parsed as it arrives; a
  download-server override and a Technic pack or Solder URL accept `http` and `https` only,
  are trimmed, and declare a blank value unset, as the handlers that build the clients read
  them.
- Enum-like members use `OneOfAttribute` with the matching the consumer applies: a mode is
  case-insensitive, provider names are trimmed and case-insensitive, a member whose empty
  value means unset (the import mode, the skin model) declares `AllowEmpty`. A list of
  enum-like strings carries the attribute on the list itself, with a message naming the
  entries.
- Dynamic-shape bodies (`JsonElement` members such as `overrides` and `values`) validate their
  shape in `IValidatableObject`; a value of the wrong type inside them is refused by the
  handler as the `invalid_request` envelope, never coerced to a default (section 2.2). The
  kind a settings value must have is declared: a global setting through its key's default,
  an instance setting through its current value or, when it carries neither, through the
  kind its key stores (`InstanceKeyEntry.StoredKind`). A number is a 32-bit integer when the
  declared kind is `int`; one outside that range is refused like a string would be. A
  JSON-shaped key declares its shape on its entry (`JsonShape`: `Env` on both layers, the
  instance's loader, shortcut and linked-instance lists), and the shape rules every element:
  `Env` is an object with distinct member names and string values, the lists arrays of
  strings, `shortcuts` an array of objects holding exactly a string `name`, a string
  `filePath` and an integer `target` from 0 to 2. The value arrives as the native JSON or as
  the legacy JSON-text string and is handed on as the JSON text the stored converters read,
  so no element is dropped on the way in — with one exception: a shortcut whose file path
  does not exist is dropped by the stored converter at the write, since a rule never touches
  the file system. JSON `null` and a blank string reset the member, and anything else is
  refused. The settings views emit the native JSON of such a key, an unset member as the
  empty shape.
- A settings body commits as one store write (`SettingsObject.SetMany`): a refused value
  lands none of its keys, the time trio included, and one write may move both sides of a
  pair. A value equal to the setting's effective value is not an override and is not
  written, as with a single write; a JSON-shaped value is handed on as text and never
  equals the stored member, so writing one again re-persists it.
- A multipart form body binds no record by itself. The handler constructs its form-derived
  record (`SkinUploadRequest`, `CapeChangeRequest`), which carries `[ValidatableType]` and
  rules declared like every other record's, and runs it through the engine. The body-shape
  checks before that (content type, a missing file part) are a bare `invalid_request`; a
  rule the handler keeps on a raw form field (the skin-library store's name) writes the
  envelope through `ApiJson.Error(failures)` with the engine's message shape.
- Route and query parameters that carry a rule bind through an `[AsParameters]` positional
  record with the same conventions. An enum-like parameter stays a string and its rule
  asserts the parse the handler then runs, like a body string (section 2.2): binding it to
  the domain type would replace the matching it has today.

### 5.5 What stays in the handler

Resource lookup (`*_not_found`), state preconditions (`409`), membership that depends on
service state (`unknown_setting`, a detected migration source), and any check that probes the
file system. These are environment checks, and they keep their current codes.

## 6. Legacy import

The Prism importers coerce an unparsable legacy value to `0`, `""` or `false` through
`Variant`. With refusing writes such a value fails the whole import, and with load-time checks
it warns at every start. An importer therefore leaves a member unset when its legacy value
does not read; the member then inherits its default.

A legacy value that reads but breaks a rule is not imported either: the member keeps the
value it had before the import (an instance member stays unset), and the value is reported
with its key and the rule that refused it — one warning per value on the Prism import, the
task's status line on the flint migration. A refusal never fails the whole import; the
parts that did not land are named.

Only a failure the file did not already carry is the import's to clear: a refusal on a
member the import did not touch is the user's own value and is left alone. A cross-member
rule names one member of the pair it rules (the memory pair names the maximum, whichever
side moved), so the member the rule named goes back to its pre-import value first, then the
other members of its domain the import changed, one at a time, until one return clears the
failure; when none does alone, the whole changed domain goes back. An instance layer has no
pre-import values: its set keys go back to inheriting the same way, the named key first, and
when no single key clears the failure the keys of the named member's gate family go back
together. An instance layer whose refusal nothing clears is the one exception: its
conversion is reported as failed.

## 7. Not covered

- Wire and file format parsing: converters and `*Json` readers own shape failures.
- Checks that depend on run-time state inside tasks: a task keeps reporting a failure as text.
- `ProblemContainer`: a loaded component keeps its problems as advisory data.

## 8. Guarantees held by tests

- `FlintValidation.Validate` throws for a type without metadata, so a missing `[ValidatableType]`
  root fails the first test that validates that type.
- Every request record of the Web assembly resolves to validation metadata, rule-bearing
  records (a member attribute or an `IValidatableObject`) reached by an endpoint or not.
- Every request record has rule tests that need no host.
- Each declaration shape of section 5.1 has a test for an absent member and for JSON `null`.
- Every global settings key declares a kind (its default is never `null`), so the settings
  PUT refuses no writable key.
