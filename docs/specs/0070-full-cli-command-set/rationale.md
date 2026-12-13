# 0070. Full CLI command set: rationale

## Context

The CLI core (spec 0031) set the rules every command follows and left "the generated command tree" to this feature. Since then each service feature added its own hand written commands (functions, secrets, webhooks, realtime rules, agent tokens), each with its own small request and response types. The contract now holds 206 management operations, and the design spec says commands that call the API are generated from the contract, with workflow commands hand written, so that nothing is written twice and the CLI, SDKs and MCP stay in step.

Several features handed this one their CLI work: projects and platforms (spec 0012), keys (spec 0013), storage `ls|cp|rm` and signing a link (specs 0041, 0043, 0045), email sending, topics and templates (specs 0054, 0056) and `logs` (spec 0065). The scope row adds `context`, a project summary for AI chats. Writing all of these by hand would add about a hundred command classes, each a chance to drift from the rules.

The CLI is a Native AOT binary under MIT that may reference `Orvano.Wire` only, so it cannot read the contract with reflection or load server code, and every JSON read must be trim safe. The generator (`Orvano.SdkGen`, spec 0015) already reads the contract strictly and writes owned folders with a `--check` mode CI runs.

## Options considered

### Option 1: a generated operation table plus one hand written runtime, steered by a command map

The generator writes one data table (an `OperationSpec` per operation: method, path, parameters, body fields, hints) and a hand written runtime builds the commands from it at startup. A hand written `cli/commands.yaml` places every operation in the tree, names the hand written ones and gives the few overrides (flag renames, confirmations, an agent variant). Generated commands pass the server's JSON through.

**Pros**:
- The CLI's rules live in one runtime, tested once, used by every generated command.
- A contract change that the CLI cannot place fails in the generator, at the pull request that makes it.
- No generated model types, so the binary stays small and hand written commands keep their tolerant read models.

**Cons**:
- Generic text output is less tuned than a hand written table.
- The map is one more file a server change may need to touch.

### Option 2: keep writing commands by hand

Each operation gets a command class with its own types, as features 55 to 66 did.

**Pros**:
- Every command's output and arguments can be tuned.
- No generator work.

**Cons**:
- About a hundred more classes, each a place to forget a rule (`--dry-run`, keys, paging).
- Nothing forces the CLI to follow the API: new endpoints silently lack commands, against the design spec's contract first principle.

### Option 3: generate typed client, models and command classes

The generator writes C# records for every schema, a source generated JSON context, a typed client method per operation and one command class per operation.

**Pros**:
- Typed access everywhere, including in hand written commands.
- Generated code reads like hand written code.

**Cons**:
- Hundreds of records and their serializer metadata grow the AOT binary and the generated diff on every contract change.
- Strict models break an older CLI on an additive field unless every type is made lenient, which hand written read models already are.
- The command classes would still need one shared runtime for the rules, so the extra code buys little.

### Option 4: embed the contract and build commands at run time

The binary embeds `openapi.json` and builds the command tree from it on every start.

**Pros**:
- No generator change.
- The CLI always matches the contract it was built with.

**Cons**:
- Parsing about a megabyte of JSON on every start, for every command, including `--version`.
- A shape the runtime cannot handle fails at the user's terminal instead of in CI.
- The map's checks would also run at start, or not at all.

## Rationale

Option 1 keeps the design spec's promise (commands that call the API are generated from the contract) at the smallest cost in code and binary size, and it moves every failure to build time: the generator already reads the contract strictly, so adding a map check there means a new endpoint without a CLI home fails its own pull request, as a new endpoint without an MCP decision does in `McpTools.Lint`. Keeping the rules in one runtime means spec 0031's behaviour (keys, retries, dry runs, exit codes, non interactive mode) is implemented and tested once for about a hundred commands.

Passing JSON through, instead of generating models (option 3), follows from how the CLI is used: `--json` users want the server's exact answer, and the text output only needs scalar fields, which the generator can name from the schema. Hand written commands keep their small read models, which already tolerate added fields; spec 0031's line that they would be generated is settled the other way here.

Storage, logs and context stay hand written because each is a workflow, not one call: `cp` chooses between one request and tus and resumes, `logs --follow` polls with an overlap and backs off, and `context` joins five reads into a summary with no secrets. The remote path syntax `<bucket>:<path>` follows `scp` and `rsync`, which developers know, and stays unambiguous because bucket names are at least two characters (a Windows drive is one). Confirmations for generated deletes reuse spec 0031's exit `8` and `--yes`, because a generated tree makes deleting a project as easy to type as listing one. Runner up for that: no confirmation, relying on `--dry-run`, as the earlier hand written deletes do.

## References

**Project sources**:
- `docs/design/spec.md`, CLI section and contract first principle
- Spec 0031 (CLI rules), spec 0015 (generator), spec 0045 (tus threshold and chunk size), spec 0065 (log stream and follow handover), spec 0061 and 0067 (approvals for agent deletes)
