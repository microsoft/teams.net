# StreamingBot

Shows streaming responses in Teams using `TeamsStreamingWriter`, including incremental updates, per-stream placement, finalization, and stream reuse.

## Prerequisites

- Bot registered and installed in Teams.
- Azure OpenAI (optional) — enables live model output on the default message path. Without it, the
  default path streams a canned response instead. To enable, set:
  - `AzureOpenAI__Endpoint`
  - `AzureOpenAI__ApiKey`
  - `AzureOpenAI__Deployment`

## What it shows

- Informative progress updates while work is running.
- Incremental token/text appends from a streaming chat response.
- Final response with an adaptive card, citation entity, and feedback entity.
- Independent sequential and concurrent streams with different placement.

## Commands / Flows

| Input | Behavior |
|---|---|
| any text | Streams progress + model output (or a canned response when Azure OpenAI isn't configured), then sends the final response |
| `extended markdown` | Streams content that demonstrates extended-markdown features (task lists + strikethrough), setting the format per-chunk via `AppendResponseAsync(new MessageActivityInput().WithText(text, TextFormats.ExtendedMarkdown))` — the fix under test |
| `multi stream` | Runs independent thread-default and match-level responses sequentially, awaiting both finals |
| `concurrent streams` | Runs default and match-level streams together, with labelled final cards and both finalizations awaited |

Thread placement starts a thread under an eligible top-level chat message; MatchLevel keeps the inbound level. Both stay in the existing thread for already-threaded chats and channels. The Teams service can throttle concurrent streams; this sample does not add retries.

## Reusing a Writer

After successful finalization, another append starts a response on the same writer and placement:

```csharp
TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);
await writer.AppendResponseAsync("First response");
await writer.FinalizeResponseAsync();
await writer.AppendResponseAsync("Second response");
await writer.FinalizeResponseAsync();
```

Use separate writers for independent responses or different placement.

## Running the Sample

~~~bash
dotnet run --project samples/StreamingBot/StreamingBot.csproj
~~~

In Teams, send a normal prompt, `multi stream`, and `concurrent streams` to try the streaming paths.
