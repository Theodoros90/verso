# ADR 0087: AI provider connections: self-hosted models and Azure OpenAI

- Status: **accepted** (implemented 2026-12-28); **accepted by the owner 2026-12-28**. The owner answered "build ADR 0087 with its defaults" the same day, which approves open question 1 (Azure OpenAI under the controls in section 2) and the defaults of questions 2 to 4.
- **Not tried with a real Azure OpenAI resource.** Of real model servers only Ollama was tried, with Test connection (see [addendum 1](#addendum-1-ollama-vllm-and-custom-rest-endpoints-2026-12-28)). All automated tests use scripted answers. See [Implementation notes](#implementation-notes) and [Not confirmed yet](#not-confirmed-yet).
- Requested by the product owner on 2026-12-28, after asking whether the app supports cloud AI providers as well as local and self-hosted AI.
- Changes ADR 0027, 0028, 0030, 0031 and 0045, which allow only a model on the bank's own server. Uses the address rules of ADR 0017.
- Extended by [ADR 0088](0088-more-cloud-ai-providers.md): OpenAI, Anthropic, Google Gemini and AWS Bedrock, and a list of approved cloud providers (`AiConnections:CloudProviders`).
- [Addendum 1](#addendum-1-ollama-vllm-and-custom-rest-endpoints-2026-12-28) (implemented 2026-12-28, **accepted by the owner 2026-12-28**): Ollama, vLLM and custom REST AI endpoints.
- New package: none. Migration: one. New endpoints: yes, for AI connections.

## Context

Five features call a model: Extract fields, Classify document, Draft text, Suggest mappings and the Assistant. Each sends one OpenAI-style chat request through an ordinary API connection (ADR 0017).

That leaves three problems:

1. **Verso can't tell a bank server from a cloud service.** ADR 0027 decided that documents stay on a bank server, but nothing enforces it. Unless `ApiConnections:AllowedHosts` is set, an API connection to a public AI service would receive document text, with no warning or approval.
2. **Today's request doesn't suit every Azure OpenAI model.** Microsoft's documentation (read 2026-12-28, see [Sources](#sources)) shows these differences:

   | Verso sends | Azure OpenAI |
   |---|---|
   | `max_tokens` | Deprecated in favour of `max_completion_tokens`. Doesn't work with o1 series models |
   | `temperature` | Not supported by most reasoning models |
   | `maxItems` in the answer schemas of Suggest mappings and the Assistant | Not supported in structured outputs |
   | Up to 130 properties in an Extract fields schema (30 fields, 5 of them lists of 20 columns) | At most 100 |

3. **Authors type the model name by hand** in every step, and nobody approves which models may be used.

## Decision

### 1. AI connections

An administrator adds them in Configuration, Connections, with a new type **AI provider**. They are kept in `connections.AiConnections`.

| Field | Rule |
|---|---|
| `key`, `name` | As for other connections. The key can't be one an API connection uses, and the reverse |
| `provider` | `self-hosted` or `azure-openai`. Chosen at creation, never changed |
| `address` | Self-hosted: the server's OpenAI-compatible root, https only. Azure: the resource name and one of two fixed endings, `.openai.azure.com` or `.services.ai.azure.com`; Verso adds `/openai/v1` |
| `authType` | Self-hosted: `none`, `bearer` or `api-key`. Azure: `api-key` or `entra` (tenant id, client id, client secret) |
| `models` | 1 to 20 approved models: the name (for Azure, the deployment name), a label and the kind, `standard` or `reasoning` |
| `processingLocation` | Azure only, required: where the bank's deployment processes data, such as "EU Data Zone". It is a note for people; **Verso can't check it** |
| Permissions | See section 2 |

- Secrets are write-only and encrypted with `Secrets__MasterKey`.
- Connections are deactivated, never deleted. Export / import doesn't carry them.
- **A published workflow can't move from a bank server to the cloud unnoticed**, because the provider is fixed and keys are never shared or reused.

### 2. What may be sent to the cloud

Bank data goes to a cloud provider only when all of these allow it:

| Control | Who sets it | Default |
|---|---|---|
| `AiConnections:CloudEnabled` in the Worker's configuration | Whoever runs the servers | Off |
| Workflows that may use the connection (up to 50) | Administrator, on the connection | None |
| "Allow Suggest mappings" (field names only) | Administrator, on the connection | Off |
| "Allow the Assistant" (workspace data and masked run data) | Administrator, on the connection | Off |

- Allowing any of the last three shows what will leave the bank and asks for confirmation. Each change is audited.
- The Worker checks these before it decrypts the secret. The designer warns when a workflow isn't on the connection's list.
- A self-hosted connection allows all workflows and both features by default.
- **Verso never switches provider by itself.** If a bank server is down, the step fails or is retried as today. It doesn't fall back to the cloud.
- Designer test runs call the model for real, so the same controls apply to them.

**Documents are not masked.** Extract fields and Classify document send up to 30,000 characters of the document as they are, including names and account numbers. Masking them would remove the values the step has to read.

### 3. Self-hosted means a private address

For a self-hosted connection, the Worker connects only to private addresses (`10/8`, `172.16/12`, `192.168/16`, `fc00::/7`). This is checked on the address actually connected to. A bank that uses public address ranges internally lists them in `AiConnections:InternalNetworks`. Host names ending in Azure OpenAI's two endings are refused too, because a private link can give them a private address.

**The same rule applies to AI calls through an ordinary API connection.** Existing workflows keep working with their API connection when the model server has a private address. One with a public address stops with `ai.address_not_internal` until its network is listed. Other uses of API connections, such as Fetch from API, don't change.

This can't detect a bank server that forwards requests to a cloud service.

### 4. Steps, Suggest mappings and the Assistant

- The steps keep their `connection` and `model` settings, so there is no change to saved workflows. The dropdown lists AI connections first, then API connections marked "older setup".
- With an AI connection, `model` is a dropdown of its approved models. The Worker refuses any other model.
- The Worker looks for the key among AI connections first, then API connections.
- `Assistant:Connection` and `Assistant:Model` may name an AI connection and one of its models.
- `AiExtract:DevModelUrl` for Ollama on a developer's machine stays as it is, in Development only.

### 5. The request for each provider

The prompts, the fixed answer schema and Verso's checks of every value stay the same. Only the request differs:

| | Self-hosted | Azure, `standard` | Azure, `reasoning` |
|---|---|---|---|
| Path after the root | `/chat/completions` | `/chat/completions` | `/chat/completions` |
| Answer limit | `max_tokens` | `max_completion_tokens` | `max_completion_tokens`, plus 8,000 |
| `temperature` | As today | As today | Not sent |
| `store: false` | Not sent | Sent | Sent |
| `maxItems` in the schema | As today | Removed | Removed |

- **Why 8,000 more:** on reasoning models the limit also covers the model's hidden reasoning. Classify document allows 64 tokens today, which reasoning alone could use up. The number is a starting point, to be checked against a real model.
- A self-hosted model marked `reasoning` is sent the Azure reasoning form without `store`.
- Removing `maxItems` loses no protection: Verso already drops extra rows and actions itself.
- An Extract fields step with more than 100 properties in total is refused for Azure before anything is sent (`ai.schema_too_large`). The designer warns about it earlier.

**Signing in to Azure with `entra`:** the Worker asks `https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token` for a token with the client id and secret. Microsoft's pages name two different scopes, `https://ai.azure.com/.default` and `https://cognitiveservices.azure.com`. The build uses the first, from the v1 examples; it is not confirmed on a real resource.

### 6. Filtered and refused answers

Azure checks prompts and answers for harmful content and can block an ordinary document by mistake.

| What happens | How Verso sees it | Code |
|---|---|---|
| The prompt is blocked | HTTP 400 with the error code `content_filter` | `ai.content_filtered` |
| The answer is blocked | `finish_reason` is `content_filter` | `ai.content_filtered` |
| The model declines | The answer has a `refusal` | `ai.refused` |

For the three steps, the run takes `failed`. If that isn't connected, the run ends Rejected with the step's existing code. It isn't retried, because the same document would normally be blocked again. Connect `failed` to a path where a person handles the document. For Suggest mappings and the Assistant, the page shows the message.

To recognise the first case, Verso reads at most 16 KB of a 400 answer and keeps only its error code. The provider's text is never shown, stored or logged.

### 7. Other codes and retries

| Code | Meaning |
|---|---|
| `ai.cloud_disabled` | `AiConnections:CloudEnabled` is off |
| `ai.use_not_allowed` | The connection doesn't allow this workflow or feature |
| `ai.model_not_allowed` | The model isn't on the connection's list |
| `ai.address_not_internal` | A self-hosted server has an address outside the bank's networks |
| `ai.schema_too_large` | Too many fields for the provider |

These are setup faults: the run fails and isn't retried. Timeouts, 429 and 5xx are retried as today. A retry sends the document again.

### 8. Test connection

The administrator picks one of the connection's models. The Worker sends one small request with **made-up text**, in the exact form section 5 gives for that model, and checks that the answer follows the schema. This finds a wrong deployment name, kind or key before a workflow does. The provider may charge for it. For Azure, `CloudEnabled` must be on; the permissions in section 2 don't have to be.

### 9. What is kept and audited

- **Step result:** adds the provider and, when the answer reports them, the tokens used.
- **Audit:** changes to a connection, its models and its permissions, and two entries for every request to a cloud provider. `AiCloudRequestSent` is written before anything is sent and holds the feature, run and step, connection, model, processing location and number of characters. `AiCloudRequestAnswered` follows with the result code, duration and tokens.
- **Publish audit:** the existing `aiExtractions`, `aiClassifications` and `aiDrafts` add the provider.
- **Never kept or logged:** secrets, the document's text, the prompt and the raw answer.

### 10. Code, migration and endpoints

- One `AiModelClient` in Application replaces the connection lookup and request-building now repeated in the steps, Suggest mappings and the Assistant. It handles both providers; there is no plug-in system for providers.
- Only the Worker calls a model. The API never does.
- **Migration `AiConnections`:** `connections.AiConnections` and `connections.AiConnectionTests`.
- **Endpoints:** `/api/v1/ai-connections` for administrators, and `/api/v1/ai-connection-options` (keys, names, provider and models, never addresses) for the designer.
- **Grants** follow the other connections: the Worker reads a connection but can't change it.

## Example

```
File upload → Classify document (bank-llm, self-hosted) → Extract fields (azure-eu, gpt-4.1) → Human review → Archive
```

`azure-eu` works here only when `CloudEnabled` is on and this workflow is on its list.

## Alternatives considered

- **Keep API connections and add a "cloud" tick box.** Less work, but an administrator who forgets the tick sends documents to the cloud with nothing to stop it.
- **A block list of known AI services.** It would always be incomplete. Requiring a private address also covers services nobody has thought of.
- **All providers at once.** OpenAI, Anthropic and Google Gemini each need their own terms, sign-in and tests. Each can be added later with an addendum to this ADR.
- **The Azure OpenAI SDK.** The features need one POST, which `HttpClient` already sends.
- **Azure's Responses API.** Microsoft supports structured outputs on both. Chat completions is also what the self-hosted servers use.
- **Automatic fallback to the cloud.** It would send documents out of the bank at the moment nobody is watching.

## Consequences

- The decision to keep AI data inside the bank becomes a rule Verso enforces, with one approved and recorded way around it.
- **The bank must approve the cloud use itself**, including outsourcing and data protection rules. The points below are Microsoft's statements, not something Verso controls:
  - Prompts and answers aren't used to train the base models.
  - A Global deployment may process data in any geography where the model is deployed. Data Zone stays within the zone and Standard within the chosen geography. The bank should choose Data Zone or Standard.
  - Flagged content may be reviewed by people. A customer can apply to change this, but not for models first made available on or after 15 January 2027.
- **A model server with a public address stops working** until its network is listed. The release notes must say so.
- The Worker servers need outbound access to the Azure resource and, for `entra`, to `login.microsoftonline.com`.
- Cloud use costs money per request. Verso records tokens but sets no spending limit; the bank sets that in Azure.
- Models differ, so changing one can change results. Test on synthetic documents first.
- **Not included:** other cloud providers, Azure Government and Azure China, client certificates, sending pictures to a model, spending limits, and masking documents.

## Tests

- **Requests:** the exact body for each provider and kind, for all five features.
- **Controls:** each one refused on its own, before the secret is decrypted and with nothing sent.
- **Addresses:** private, public, listed networks, a name that resolves to a public address, Azure names on a self-hosted connection, and an existing API connection.
- **Answers:** filtered prompt, filtered answer, refusal, cut off, 429 and a token request that fails.
- **Compatibility:** workflows published before this change run unchanged against a private address.
- **Connections and frontend:** secrets never returned, grants, role checks, dropdowns, confirmation texts and audit entries.
- **By hand, with synthetic documents:** a self-hosted server over https, and an Azure resource with one `standard` and one `reasoning` deployment, using both sign-in types.

Documents to update with the build: ADR 0027, 0028, 0030, 0031 and 0045 (a note pointing here), `docs/api.md`, `docs/runbook.md`, the OpenAPI snapshot and generated types, and `CLAUDE.md` (its AI rule and list of approved integrations).

## Implementation notes

Where the build differs from the text above, or fills a gap in it:

- **Two audit entries per cloud request**, not one. With a single entry at the end, a Worker that stopped mid-request would leave no record of what it had sent. If the first entry can't be saved, nothing is sent.
- **A key belongs to one connection**, whether AI or API. Otherwise a published step could start to mean another provider.
- **A third Azure host ending**, `.cognitiveservices.azure.com`, is refused for bank servers too: it is another name for the same resources.
- **No proxy for bank servers.** A proxy would hide the address the Worker really connects to. The token request of an API connection isn't bound by the private-address rule, because it carries no bank data.
- **Chosen workflows are stored by id**, at most 50, and a cloud connection can never be set to all workflows.
- **`ApiConnections:AllowedHosts` doesn't cover AI connections.** They have their own address rules.
- **`Test connection` always uses the real address rules**, also in Development when `AiExtract:DevModelUrl` is set.
- **The Assistant page says when questions go to a cloud provider.** `GET /api/v1/assistant` has a new `provider` field for it.
- The `failed` messages of Extract fields and Classify document now say the document "can't be used" instead of "can't be read", because a filter can also stop a readable one.

## Not confirmed yet

Microsoft's pages didn't settle these points. They must be checked on a real Azure resource before the first use with bank data:

- Whether the token scope the build uses works for `entra`.
- Whether `max_completion_tokens` works on every `standard` model.
- Whether there is a limit on the number of values in a schema's list of choices. The Assistant and Suggest mappings use long ones.
- The exact error body for a filtered chat prompt. The published example is for the older completions API.

## Open questions for the owner (answered 2026-12-28: yes to 1, the defaults for 2 to 4)

1. **May Verso send bank documents and data to Azure OpenAI, under the controls in section 2?** This is the approval the build needs. There is no default. If the answer is no, sections 1, 3 and 4 are still worth building for self-hosted models only.
2. **Should the private-address rule also apply to existing API connections?** Default: yes. Without it, a cloud service can still be reached through an ordinary API connection.
3. **May the Assistant use the cloud at all?** Default: yes, as a separate permission that is off. It sends workspace details and, for Auditors and Administrators, masked run data.
4. **Is there an Azure OpenAI resource to test with?** Default: build against a scripted server and list the real check as open.

## Addendum 1: Ollama, vLLM and custom REST endpoints (2026-12-28)

Status: **accepted** (implemented 2026-12-28); **accepted by the owner 2026-12-28**. The product owner asked for the provider list's group "In the bank" to be called "Local & Self-Hosted AI" and to offer Ollama, vLLM, a custom OpenAI-compatible API and a custom REST AI endpoint.

| `provider` | Shown as | Request |
|---|---|---|
| `ollama` | Ollama | Chat completions, as before |
| `vllm` | vLLM | Chat completions, as before |
| `self-hosted` | Custom OpenAI-compatible API | Chat completions, as before. Only the name on the screens changed; saved connections keep working |
| `custom-rest` | Custom REST AI endpoint | The administrator's own JSON |

**All four are the bank's own servers and follow section 3**: https only, a private address or a listed network, never a cloud provider's name, everything allowed on a new connection, and no cloud audit entries. Ollama and vLLM are separate choices so that the form can help and the step results name the server; Verso calls them the same way. A provider still can't be changed after saving.

**A custom REST endpoint** has three more settings:

- **`requestTemplate`**: one JSON object, at most 20,000 characters. Its text values may hold the pieces `{{model}}`, `{{system}}`, `{{prompt}}`, `{{messages}}`, `{{schema}}` and `{{maxTokens}}`. A value that is only a piece becomes that value (a list, an object or a number where it is one); a piece inside other text is written as text. `{{messages}}`, or both `{{system}}` and `{{prompt}}`, is required, so the model always gets Verso's instructions. Pieces are filled in once and written as JSON, so a document's text can't change the request or bring in another piece.
- **`answerPath`**: where the answer is in the reply, such as `response` or `choices[0].message.content`. The answer there is the JSON object, or text that holds it. Anything else is `ai.bad_answer`.
- **`clientId`**: with an API key, the name of the header that carries it.

Verso posts to exactly the typed address. It still checks every value of the answer as before.

Limits:

- The reply must be one JSON document. Streamed replies don't work.
- Verso can't tell why such an endpoint stopped early or refused, because each does it in its own way. An incomplete answer is `ai.bad_answer`, and token counts are not recorded.
- Without `{{schema}}` the model gets only the written instructions, so wrong answers are more likely.
- Ollama has no https of its own, and a `localhost` address is refused as for every connection. It needs a reverse proxy with a certificate.

Migration `CustomRestAi` adds two columns with empty values. No package and no new endpoint.

**Checked:** both request forms (chat completions, and the suggested template, which is the form of Ollama's own `/api/generate`) gave the right answer about a made-up invoice when sent straight to Ollama 0.40.25 on the development machine. **Test connection through Verso** also succeeded the same day for an `ollama` connection with `qwen2.5:1.5b` (8.6 s) and `qwen2.5:3b` (18.6 s), over https through a local reverse proxy. It checks that the answer has the right fields, not their values. Not tried: a whole workflow through such a connection, a `custom-rest` connection through Verso, vLLM and other REST endpoints. The automated tests use scripted answers.

## Sources

Microsoft Learn, read 2026-12-28:

- [API version lifecycle](https://learn.microsoft.com/en-us/azure/ai-foundry/openai/api-version-lifecycle): the v1 address, sign-in and token scope
- [Structured outputs](https://learn.microsoft.com/en-us/azure/ai-foundry/openai/how-to/structured-outputs): schema limits
- [Reasoning models](https://learn.microsoft.com/en-us/azure/ai-foundry/openai/how-to/reasoning): unsupported parameters
- [Chat completions reference](https://learn.microsoft.com/en-us/azure/ai-foundry/openai/latest): `max_tokens`, `max_completion_tokens` and `store`
- [Content filtering](https://learn.microsoft.com/en-us/azure/ai-foundry/openai/concepts/content-filter)
- [Data privacy](https://learn.microsoft.com/en-us/azure/ai-foundry/responsible-ai/openai/data-privacy) and [deployment types](https://learn.microsoft.com/en-us/azure/ai-foundry/openai/how-to/deployment-types)
