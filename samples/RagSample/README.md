# RagSample

A small console app that indexes a folder and answers questions with sources. It uses the packed `ShahAgent.Rag` package, not
the project, so it works the way another app would. It isn't in the solution, because it needs the packages built first.

## Run it

From the root of the repository, build the packages:

```powershell
dotnet pack ShahAgent.Documents -c Release -o artifacts/packages
dotnet pack ShahAgent.Rag -c Release -o artifacts/packages
cd samples/RagSample
```

Without a model or a server. This shows what search finds, by words only, and writes no answer:

```powershell
dotnet run -- --offline "How long do refunds take?"
```

With a model, keeping the vectors in memory. Set `OPENAI_API_KEY` first:

```powershell
dotnet run -- --memory "How long do refunds take?"
```

With Qdrant as well (`docker compose up -d qdrant` in the root folder):

```powershell
dotnet run -- "How long do refunds take?"
```

Leave the question out to ask several. Add `--folder <path>` to use your own files; their text is sent to the model provider
unless you use `--offline`.

## Who may see what

Files in `documents/staff-only/` are found only with `--staff`. Compare:

```powershell
dotnet run -- --offline "Which refunds may support agents approve?"
dotnet run -- --offline --staff "Which refunds may support agents approve?"
```

`ChunkStore.For(...)` enforces this. A real app checks the signed-in user there.

## Settings

| Environment variable | Default |
|---|---|
| `OPENAI_API_KEY` | required, except with `--offline` |
| `OPENAI_BASE_URL` | OpenAI; set it for any compatible server |
| `CHAT_MODEL` | `gpt-4o-mini` |
| `EMBEDDING_MODEL` | `text-embedding-3-small` |
| `QDRANT_URL` | `http://localhost:6334` |
| `QDRANT_API_KEY` | none |

After changing `EMBEDDING_MODEL` to one with another vector size, delete the `rag-sample` collection in Qdrant.

If you change a library and pack the same version again, NuGet keeps using its cached copy. Delete
`~/.nuget/packages/shahagent.rag` and `shahagent.documents`, or pack a new version and pass `-p:ShahAgentVersion=<version>`.
