# ADR 0088: More cloud AI providers: OpenAI, Anthropic Claude, Google Gemini and AWS Bedrock

- Status: **accepted** (implemented 2026-12-28); **accepted by the owner 2026-12-28**. The owner answered "yes, build ADR 0088 with its defaults for all four" the same day, which approves question 1 for all four providers and the defaults of questions 2 to 4.
- **Never tried with a real provider.** All tests use scripted answers. See [Implementation notes](#implementation-notes) and [Not confirmed yet](#not-confirmed-yet).
- Requested by the product owner on 2026-12-28: "for Cloud AI Providers need also OpenAI GPT, Anthropic Claude, Google AI Gemini, AWS Bedrock Multiple models".
- Extends ADR 0087, which supports Azure OpenAI and model servers in the bank. All its rules stay as they are.
- New package: none. Migration: one, which only widens columns. New endpoints: none; the AI connection endpoints accept more providers.

## Context

ADR 0087 left these providers out because each needs its own terms, sign-in and tests. Adding them raises two separate matters:

1. **Who may receive bank documents.** Documents are sent unmasked. Each provider is another company, or another contract, that the bank must approve. They differ in where they process data and how long they keep it.
2. **How to call them.** Only OpenAI takes the request Verso sends to Azure today. The other three have their own request, answer and sign-in formats.

## Decision

### 1. Four new providers

| `provider` | Shown as | Service Verso calls | Sign-in |
|---|---|---|---|
| `openai` | OpenAI (GPT) | OpenAI API, chat completions | API key |
| `anthropic` | Anthropic (Claude) | Claude API, Messages | API key |
| `google-gemini` | Google Gemini | Google Cloud (Vertex AI), `generateContent` | Service account key |
| `aws-bedrock` | AWS Bedrock | Bedrock Runtime, Converse | AWS access key id and secret key |

- **Google through Google Cloud, not the Gemini Developer API** (the one with a key from AI Studio). The Developer API's terms say paid data may be stored or cached in any country where Google or its agents have facilities. Google Cloud has an EU endpoint that keeps processing in the EU.
- **One Bedrock connection can hold models from several companies**, such as Claude, Llama, Mistral and Amazon Nova. The model must support structured output in Converse. Test connection shows whether it does.
- **Bedrock with an access key, not a Bedrock API key.** AWS recommends long-term Bedrock API keys for exploration only, and short-term ones last at most 12 hours. The Worker signs each request with AWS Signature Version 4, using .NET's built-in HMAC-SHA256.

### 2. The same controls as Azure

Everything in ADR 0087 section 2 applies to all four:

- Nothing is sent unless `AiConnections:CloudEnabled` is on and an administrator allowed that workflow or feature on the connection.
- The provider of a connection never changes, and Verso never switches provider by itself.
- Every request is audited before it is sent and after it is answered.

**One new control:** `AiConnections:CloudProviders`, a list in the Worker's configuration of the cloud providers the bank has approved. **It starts with `azure-openai` only**, so turning `CloudEnabled` on doesn't open all five. A provider that isn't listed fails with `ai.provider_not_enabled`, before the secret is decrypted. Test connection obeys it too.

### 3. Where data is processed

Verso builds the host name from a choice, so nobody types a cloud address. The location is taken from that choice, not typed as a note.

| Provider | The administrator chooses | Host | Processing in the EU? |
|---|---|---|---|
| OpenAI | Europe, United States or Global | `eu.api.openai.com`, `us.api.openai.com`, `api.openai.com` | Yes with Europe. OpenAI must first approve the account, and the region is fixed when the OpenAI project is created |
| Anthropic | United States or Global | `api.anthropic.com`, with `inference_geo` `us` or `global` | **No.** Anthropic offers only these two, and stores data in the US |
| Google Gemini | Google Cloud project id, and EU, United States or Global | `aiplatform.eu.rep.googleapis.com`, `aiplatform.us.rep.googleapis.com`, `aiplatform.googleapis.com` | Yes with EU, for the models offered there |
| AWS Bedrock | An AWS region, such as `eu-central-1` | `bedrock-runtime.{region}.amazonaws.com` | Yes with an EU region, unless the model id starts with `global.` |

- **To use Claude with EU processing, use Bedrock** in an EU region with an `eu.` model id, not a direct Anthropic connection.
- Bedrock chooses its processing area by the start of the model id. For an EU region, Verso shows the location as "EU" for `eu.` ids, "the region" for ids without an area, and "worldwide" for `global.` ids. It refuses ids of another area, such as `us.`, with an EU region.
- A choice outside the EU is allowed, but the form says so and asks for confirmation.
- `ai.address_not_internal` also covers these hosts: a self-hosted connection or an older API connection used for AI can never reach them.

### 4. The request for each provider

The five features keep building one request, as today. `AiModelClient` translates it just before sending and translates the answer back. Prompts, answer schemas and Verso's checks of every value stay the same.

| | OpenAI | Anthropic | Google Gemini | AWS Bedrock |
|---|---|---|---|---|
| Path | `/v1/chat/completions` | `/v1/messages` | `/v1/projects/{project}/locations/{location}/publishers/google/models/{model}:generateContent` | `/model/{model}/converse` |
| Instructions | A message | `system` | `systemInstruction` | `system` |
| Answer schema | `response_format` | `output_config.format` | `generationConfig.responseSchema` | `outputConfig.textFormat` |
| Answer limit | `max_completion_tokens` | `max_tokens` | `maxOutputTokens` | `inferenceConfig.maxTokens` |
| `temperature` | `standard` models only | Never | `standard` models only | `standard` models only |
| Also sent | `store: false` | `anthropic-version: 2026-10-21` | | |

- **Reasoning models** get 8,000 more tokens and no `temperature`, as on Azure. Current Claude models always reason or do so by default, so the form suggests `reasoning` for them.
- **`temperature` is never sent to Anthropic**, because this API version refuses it for every model.
- **Google writes "may be empty" differently:** `["string", "null"]` becomes `nullable: true`.
- **`maxItems` is removed for all four.** Anthropic and Bedrock refuse it. Verso already drops extra rows itself.

### 5. Limits on the answer schema

Extract fields can ask for up to 30 fields, 5 of them lists of 20 columns. Not every model accepts that:

| Provider | Limit | What Verso does |
|---|---|---|
| Azure OpenAI | 100 properties | As today |
| OpenAI | 5,000 properties, 1,000 choices | No check needed |
| Anthropic and Bedrock | Bedrock documents at most 16 values that may be empty, except on Claude Opus 5.6 and Sonnet 5.6 (500 properties). Anthropic has a similar limit on Claude 5.5 and earlier | See below |
| Google Gemini | No number given; a schema that is too complex is refused | The provider's refusal becomes `ai.schema_too_large` where it can be recognised |

Every Extract fields value may be empty, so **on most Claude and Bedrock models a step can ask for at most 16 values**, counting list columns. Each approved Anthropic or Bedrock model therefore gets a tick box, **"Accepts large forms"**, off by default. Without it, Verso refuses a step with more than 16 such values before sending anything (`ai.schema_too_large`), and the designer warns earlier.

The first request with a new schema can be slow: AWS says up to about 90 seconds. Test connection and the runbook say so, and the step's time limit must allow for it.

### 6. Blocked, refused and incomplete answers

These use the codes of ADR 0087: the step takes `failed`, and nothing is retried.

| Provider | Blocked (`ai.content_filtered`) | Refused (`ai.refused`) |
|---|---|---|
| OpenAI | `finish_reason` `content_filter` | The answer has a `refusal` |
| Anthropic | | `stop_reason` `refusal` |
| Google Gemini | No candidate, or `finishReason` `SAFETY`, `BLOCKLIST`, `PROHIBITED_CONTENT`, `SPII` or `RECITATION` | |
| AWS Bedrock | `stopReason` `content_filtered` or `guardrail_intervened` | |

- **`SPII` matters for a bank.** Google can stop an answer because it contains sensitive personal data, which bank documents often do.
- An answer cut off by the token limit is handled as today.
- An answer that breaks the schema (Anthropic `schema_enforcement_failed`, Bedrock `malformed_model_output`) is retried like a server error, because a second try can work.
- Anthropic's 529 and Bedrock's 408, 424, 429 and 503 are retried like a busy server.
- Any reason Verso doesn't know counts as a failure, never as a good answer.

### 7. Sign-in secrets

- Secrets stay write-only and encrypted, as today.
- **Google:** the administrator pastes the service account's key file. Verso keeps only its email address and private key, and fetches tokens from the fixed address `oauth2.googleapis.com`, never from an address in the file.
- **AWS:** the access key id is shown and the secret key is not. The runbook gives a policy that allows only `bedrock:InvokeModel` on the approved models.

### 8. Screens

- **Configuration, Connections** always shows the **AI models** group, with an **Add AI provider** button when it's empty. Today an administrator has to know to look under "Authentication".
- The provider list has two groups, **Local & Self-Hosted AI** (first called "In the bank"; see ADR 0087, addendum 1) and **Cloud**. Each cloud provider shows its processing location and which Worker settings it needs (see [Implementation notes](#implementation-notes)).
- The designer, the Assistant page and the audit name the provider, as they do for Azure.

### 9. Code

- One request translator per format, inside `AiModelClient`'s module: chat completions (existing, used by OpenAI too), Anthropic, Gemini and Converse. No plug-in system.
- **No SDKs.** Each feature sends one POST, which `HttpClient` already does. The official SDKs would add up to four packages, plus their dependencies, to the Worker.
- **Migration `MoreAiProviders`** widens `ClientId` (36 to 200 characters) and `SecretProtected`, which are too short for Google's values. Existing rows don't change.

## What each provider keeps

These are the providers' own statements, read on 2026-12-28. **Verso can't check or control them**, and the bank's contract decides. All four say they don't train models on this data by default or without permission.

| Provider | Kept by default | Shorter retention |
|---|---|---|
| OpenAI | Abuse monitoring logs, up to 30 days | Zero retention needs OpenAI's approval |
| Anthropic | Documents say prompts and answers aren't kept by default, **except on models such as Claude Opus 5.6 and Fable, which need 30 days**. Flagged content up to 2 years | An agreement with Anthropic |
| Google Cloud | Prompts may be logged to detect abuse; cached data up to 24 hours | Settings on the Google Cloud project, and an exception from abuse logging |
| AWS Bedrock | Depends on the model. Never shared with the model's maker. **Claude Opus 5.6 and Fable need a setting that lets AWS staff review content**, kept up to 30 days | Set data retention to `none` for the AWS account |

For Claude, the 30-day rule makes **Claude Opus 5.5 or Sonnet 5.6** easier choices than Opus 5.6 when the bank wants no retention.

## Alternatives considered

- **Only Bedrock, for everything but GPT and Gemini.** It covers Claude with EU processing and avoids a direct Anthropic contract. Still a good choice for the bank, but the owner asked for all four.
- **The OpenAI-compatible addresses that Google and Anthropic offer.** Less code, but Google calls its version beta and doesn't document the fields Verso needs, and Anthropic's doesn't support choosing the US for processing.
- **A gateway such as LiteLLM in the bank.** Verso would see one "bank server" and couldn't tell that documents leave the bank. It would bypass ADR 0087.
- **The Gemini Developer API as well.** Simpler sign-in, but no promise of where data is processed.
- **The official SDKs.** Safer against API changes, but more packages for the bank to approve and patch.

## Consequences

- The bank must approve each provider separately, including outsourcing and data protection rules. The software can't do that for it.
- The Worker servers need outbound access to each provider in use, and to `oauth2.googleapis.com` for Google.
- Four more outside APIs can change. Test connection is the quickest way to notice.
- The same document can give different results on different models. Test on synthetic documents before changing a model.
- **Not included:** Claude or other companies' models through Google Cloud or Azure, sign-in without stored keys (AWS roles, Google workload identity), spending limits, masking, sending pictures, and Bedrock Guardrails settings.

## Tests

- **Requests and answers:** the exact request for each provider and model kind, for all five features, and each kind of answer in section 6.
- **AWS signing:** AWS's published signing examples.
- **Controls:** a provider missing from `CloudProviders`, each ADR 0087 control for each provider, and nothing decrypted or sent when refused.
- **Locations:** every host, refused model areas, and these hosts refused on self-hosted and older API connections.
- **Compatibility:** Azure and self-hosted requests don't change by a single byte.
- **Not possible here:** a real call to any of the four. Each must pass Test connection and a trial with made-up documents before the bank uses it.

## Implementation notes

**Different from the design:**

- **The screens don't show whether the Worker has a provider enabled.** The API and the Worker share only the database, so the API can't see the Worker's settings. The form names the two settings the provider needs, and Test connection reports when one is missing.
- **Bedrock ARNs are refused as model ids**, because an ARN doesn't say where data is processed.
- **London (`eu-west-2`) and Zurich (`eu-central-2`) ask for the outside-the-EU confirmation**, because they aren't in the EU.

**Details the design left open:**

- For the new providers the connection's `address` holds the location (`eu`, `us`, `global` or the AWS region), `tenantId` Google's project id, and `clientId` the AWS access key id or Google's account address. No new columns were needed.
- `processingLocation` is worked out by the server and any typed value is ignored. A Bedrock connection lists the locations of all its models; the audit names the one of the model used.
- The confirmation is asked in the form only and isn't stored. The location is in the audit.
- A different AWS access key id needs its secret key typed again. Temporary AWS keys (`ASIA…`) are refused.
- AWS hosts are refused on self-hosted connections only when they are Bedrock's, so a bank can still run its own model server on AWS.
- An empty `CloudProviders` list means the default, Azure OpenAI. To allow no provider, turn `CloudEnabled` off.
- Test connection now waits up to 150 seconds instead of 90, for every provider.
- The texts that recognise a schema that is too large are best guesses, except Google's. Any other text gives `api.client_error`.

**Code:** `AiProviders` (hosts, locations, rules), `AiFormats` (the three request and answer formats), `AwsSignature`, and Google's token request in `ApiHttp`. The signing matches three examples published by AWS.

## Not confirmed yet

- Whether Google's EU endpoint offers the Gemini models the bank wants.
- The exact error Google and Bedrock return for a schema that is too large.
- Whether Google accepts long lists of choices, which the Assistant and Suggest mappings use.
- Whether every model that isn't Claude on Bedrock follows the schema as strictly.
- Whether 8,000 extra tokens is enough for each provider's reasoning models.

## Open questions for the owner (answered 2026-12-28: yes to 1 for all four, the defaults for 2 to 4)

1. **May Verso send bank documents and data to OpenAI, Anthropic, Google Cloud and AWS, under the controls above?** The build needs this answer, and it can be yes for some and no for others. There is no default.
2. **Should each provider need its own approval in the Worker's configuration (`CloudProviders`)?** Default: yes, starting with Azure OpenAI only.
3. **Is Google through Google Cloud acceptable, instead of an AI Studio key?** Default: yes. It needs a Google Cloud project and a service account.
4. **Should a location outside the EU be possible at all?** Default: yes, with a confirmation. If the answer is no, a direct Anthropic connection can't be offered, and Claude is available only through Bedrock.

## Sources

Read 2026-12-28:

- OpenAI: [data residency](https://developers.openai.com/api/docs/guides/data-residency), [your data](https://developers.openai.com/api/docs/guides/your-data), [structured outputs](https://developers.openai.com/api/docs/guides/structured-outputs)
- Anthropic: [structured outputs](https://platform.claude.com/docs/en/build-with-claude/structured-outputs), [schema rules](https://platform.claude.com/docs/en/build-with-claude/structured-outputs/schema-rules), [data residency](https://platform.claude.com/docs/en/manage-claude/data-residency), [data retention](https://platform.claude.com/docs/en/manage-claude/api-and-data-retention)
- Google: [Gemini Developer API terms](https://aistudio.google.com/docs/terms), [locations](https://docs.cloud.google.com/vertex-ai/generative-ai/docs/learn/locations), [data residency](https://docs.cloud.google.com/vertex-ai/generative-ai/docs/learn/data-residency), [structured output](https://docs.cloud.google.com/vertex-ai/generative-ai/docs/multimodal/control-generated-output), [inference reference](https://docs.cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference), [data governance](https://docs.cloud.google.com/vertex-ai/generative-ai/docs/data-governance)
- AWS: [structured output](https://docs.aws.amazon.com/bedrock/latest/userguide/structured-output.html), [Converse](https://docs.aws.amazon.com/bedrock/latest/APIReference/API_runtime_Converse.html), [API keys](https://docs.aws.amazon.com/bedrock/latest/userguide/api-keys.html), [geographic inference](https://docs.aws.amazon.com/bedrock/latest/userguide/geographic-cross-region-inference.html), [data retention](https://docs.aws.amazon.com/bedrock/latest/userguide/data-retention.html)
