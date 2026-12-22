# DocAI - Interview and Implementation Guide

## 1. Project Overview

DocAI is a full-stack document intelligence and Retrieval-Augmented Generation (RAG) application.

A user can:

- Register and log in.
- Upload PDF, DOCX, TXT, and image documents.
- Extract text from documents.
- View document processing status.
- Download or delete owned documents.
- Search and ask questions across selected documents or all owned documents.
- Receive an answer grounded in document context with source filenames.
- Continue a multi-turn conversation from browser-side chat history.

### Technology Stack

**Backend**

- ASP.NET Core Web API
- .NET 8
- Entity Framework Core
- SQLite
- JWT authentication
- BCrypt password hashing
- Microsoft Semantic Kernel
- Groq OpenAI-compatible API
- ONNX local embeddings
- Azure AI Document Intelligence
- Tesseract OCR
- PdfPig
- DOCX OpenXML parsing

**Frontend**

- Angular 17 standalone components
- RxJS
- Angular Router
- Angular HTTP client
- TypeScript

**Deployment**

- Backend container deployed on Render
- Frontend deployed on Vercel

---

## 2. End-to-End Architecture

```text
Angular frontend
  |
  | HTTP requests with credentials
  v
ASP.NET Core Web API
  |
  +--> JWT authentication
  +--> SQLite: users and document metadata
  +--> Local disk: uploaded files
  +--> JSON file: document chunks and embeddings
  |
  +--> Text extraction
  |      PDF: PdfPig
  |      Scanned PDF/image: Azure Document Intelligence
  |      Image fallback: Tesseract
  |      DOCX: OpenXML
  |      TXT: UTF-8 reader
  |
  +--> Chunking: 1200 characters with 200-character overlap
  +--> Embeddings: local ONNX or hashed fallback
  +--> Retrieval: cosine similarity and keyword/phrase boosts
  +--> Semantic Kernel
             |
             +--> Groq chat completion API
```

---

## 3. Authentication

### Signup

1. Angular sends the username, email, and password.
2. The API checks whether the username is already in use.
3. BCrypt creates a password hash.
4. The hash is stored in SQLite.
5. The original password is not stored.

### Login

1. The API finds the user by username.
2. `BCrypt.Verify()` verifies the submitted password against the stored hash.
3. The API creates a JWT containing:
   - Username
   - Email
   - User ID
   - Issuer
   - Audience
   - Expiration
4. The JWT is placed in an `HttpOnly` JWT cookie.
5. Browser requests send the cookie through credentialed requests.

An `HttpOnly` cookie cannot be read by browser JavaScript. `Secure` requires HTTPS, and `SameSite=None` permits the cross-origin frontend-to-backend cookie exchange.

HttpOnly cookies do not by themselves provide "zero-trust" security. CSRF protection, CORS restrictions, input validation, secure secrets, and ownership checks are still required.

### Backend Authorization

Protected API controllers use `[Authorize]`.

The JWT middleware:

- Validates the issuer.
- Validates the audience.
- Validates the expiration.
- Validates the signing key.
- Reads the JWT from the `jwt` cookie.

The user ID is read from `ClaimTypes.NameIdentifier` for document filtering and ownership checks.

---

## 4. Angular Authentication Interceptor

An HTTP interceptor intercepts Angular HTTP requests and can modify or observe them.

Your `auth-interceptor.ts` clones every request and adds:

```typescript
withCredentials: true
```

It is registered with:

```typescript
provideHttpClient(withInterceptors([authInterceptor]))
```

This causes Angular to include the JWT cookie with API requests.

An interceptor is not a security boundary. Its purpose is to attach browser request credentials consistently.

### Common Uses

- Adding authorization headers.
- Adding credentials.
- Adding correlation IDs.
- Logging requests.
- Handling expired sessions.
- Retrying requests.

---

## 5. Angular Authentication Guard

A route guard decides whether Angular Router allows navigation to a route.

The upload route uses:

```typescript
{
  path: 'upload',
  component: UploadComponent,
  canActivate: [authGuard]
}
```

Your guard checks:

```typescript
authService.isLoggedIn()
```

`isLoggedIn()` checks whether a username exists in browser `localStorage`.

- If present, navigation continues.
- If absent, Angular redirects to `/login`.

The guard improves frontend navigation but is not the backend security boundary. Browser storage can be modified and API requests can be sent directly.

The real authorization check is performed by ASP.NET Core's JWT middleware and `[Authorize]`.

| Mechanism | Location | Purpose |
|---|---|---|
| HTTP interceptor | Angular | Modifies HTTP requests |
| Route guard | Angular | Controls frontend route navigation |
| JWT middleware | ASP.NET Core | Validates authentication |
| Ownership queries | ASP.NET Core | Restricts documents to their owner |

---

## 6. Document Upload Flow

The upload implementation is in `DocumentsController.Upload()`.

```text
User chooses a file
  -> Angular creates FormData
  -> POST /api/documents/upload
  -> API reads the user ID from the JWT
  -> File is saved to local disk
  -> Document metadata is saved to SQLite
  -> Processing is started asynchronously
  -> API returns the uploaded document
```

The database stores:

- Document ID
- Owner user ID
- Original filename
- Stored filename
- Upload timestamp
- Processing status
- Extracted text

The status changes approximately as follows:

```text
Uploaded -> Processing -> Processed
                        -> Failed
```

The current processing implementation uses `Task.Run()`. An interviewer may ask how this would be improved. A production design would use a durable hosted worker or queue, a retry policy, and a task status record.

---

## 7. Text Extraction

`DocumentTextService.cs` routes a file to the appropriate extraction implementation.

| File type | Implementation |
|---|---|
| PDF with text layer | PdfPig |
| Scanned PDF | Azure Document Intelligence |
| DOCX | OpenXML XML extraction |
| TXT | UTF-8 text reader |
| Image | Azure Document Intelligence, then Tesseract fallback |
| Unsupported | `NotSupportedException` |

The extraction pipeline behaves as follows:

### Digital PDF

PdfPig reads text directly from PDF pages.

### Scanned PDF

If PdfPig returns no text, Azure Document Intelligence receives the PDF and its `prebuilt-read` model extracts text.

### DOCX

The API opens the ZIP package and reads `word/document.xml`, then extracts paragraph text elements.

### TXT

The API reads the file as UTF-8 text.

### Images

The API first tries Azure Document Intelligence. If Azure is unavailable or not configured, it tries Tesseract.

Azure OCR is an external API call. PdfPig, DOCX parsing, UTF-8 reading, and Tesseract run through local libraries.

---

## 8. Chunking

After extraction, `DocumentChunkService` divides text into overlapping chunks.

The implementation uses:

- Chunk size: 1200 characters
- Overlap: 200 characters

Example:

```text
Chunk 1: characters 0-1200
Chunk 2: characters 1000-2200
Chunk 3: characters 2000-3200
```

Overlap prevents information at a chunk boundary from being lost.

Every chunk stores:

- Document ID
- User ID
- Filename
- Chunk index
- Chunk text
- Embedding vector
- Embedding model name
- Creation timestamp

---

## 9. What Is an Embedding?

An embedding is a fixed-length numeric representation of text.

It allows the system to retrieve text by meaning rather than exact keyword matching.

For example:

```text
"How much did the project cost?"
```

may match:

```text
"The total project expense was 500 dollars."
```

even though the words are not identical.

---

## 10. ONNX in DocAI

ONNX means **Open Neural Network Exchange**.

It is a standard format for storing trained machine-learning models. ONNX models can be executed by a compatible runtime such as ONNX Runtime.

DocAI uses:

- Model: `sentence-transformers/all-MiniLM-L6-v2`
- Format: ONNX
- Dimensions: 384
- Pooling: mean pooling
- Embeddings: normalized
- Package: `Microsoft.SemanticKernel.Connectors.Onnx`

The ONNX model files are:

```text
EmbeddingModel/model.onnx
EmbeddingModel/vocab.txt
```

If both files exist, `Program.cs` registers the local embedding generator:

```csharp
builder.Services.AddBertOnnxEmbeddingGenerator(
    embeddingModelPath,
    embeddingVocabPath,
    new BertOnnxOptions
    {
        PoolingMode = EmbeddingPoolingMode.Mean,
        NormalizeEmbeddings = true
    });
```

`DocumentChunkService` calls:

```csharp
await _embeddingGenerator.GenerateVectorAsync(text);
```

That call is:

- A local library/runtime call
- Not an HTTP API call
- Executed inside the ASP.NET Core process
- CPU and memory dependent

The model is downloaded before deployment or run locally. It is not retrained by DocAI.

If the model is missing or inference fails, DocAI generates a deterministic hashed vector:

- 256 dimensions
- FNV-1a hashing
- Token and bigram hashing
- Deterministic fallback

Each chunk records whether it used:

- `all-MiniLM-L6-v2`
- `hashed-256`

Vectors from different models are not directly compared.

---

## 11. Cosine Similarity

When a question is asked:

1. The question is converted into an embedding.
2. The API loads chunks belonging to the current user.
3. Cosine similarity compares the question vector with every chunk vector.
4. Exact keyword overlap and phrase matches add a boost.
5. The top five chunks are returned.

Cosine similarity compares vector direction:

```text
dot(left, right)
cosine = ---------------------------
         |left| * |right|
```

Higher values indicate more similar text.

DocAI calculates:

- Semantic cosine similarity
- 0.03 per matching token
- 0.2 for an exact phrase match

Without an explicit document filter, chunks below `0.1` are removed.

An explicitly selected document is always considered, even if its weak match falls below the threshold.

---

## 12. User Filtering and Document Isolation

Every document and chunk has a `UserId`.

The search filters chunks by:

```csharp
chunk.UserId == userId
```

If document IDs are supplied, search is further restricted to those document IDs.

Download and delete operations also load the document and verify:

```csharp
document.UserId == userId
```

This prevents another authenticated user from downloading or deleting a document belonging to someone else.

A mismatched owner returns `403 Forbidden`.

---

## 13. Semantic Kernel

Semantic Kernel is Microsoft's orchestration library for LLM and AI operations.

In DocAI, it provides:

- `IChatCompletionService`
- Chat history objects
- OpenAI-compatible provider integration
- System prompts
- Execution settings
- Abstraction over the LLM provider

Groq is accessed using Semantic Kernel's OpenAI-compatible connector.

### Provider Registration

In `Program.cs`:

```csharp
builder.Services.AddOpenAIChatCompletion(
    modelId: llmSettings["Model"] ?? "openai/gpt-oss-120b",
    endpoint: new Uri(
        llmSettings["BaseUrl"] ?? "https://api.groq.com/openai/v1"),
    apiKey: llmSettings["ApiKey"]);
```

This registers `IChatCompletionService` in ASP.NET Core dependency injection.

---

## 14. Where the LLM Is Called

The external LLM call is in `RagService.cs`.

```text
Angular
  -> POST /api/rag/ask
  -> RagController.Ask()
  -> RagService.AskAsync()
  -> IChatCompletionService.GetChatMessageContentAsync()
  -> Groq API
```

The actual call is:

```csharp
var reply =
    await _chatService.GetChatMessageContentAsync(
        chat,
        settings,
        cancellationToken: cancellationToken);
```

This call is external because it sends the prompt to Groq's API endpoint.

ONNX embedding generation is a separate local call and is not an LLM call.

### Query Rewriting

For a follow-up question, `RagService` uses the conversation history to rewrite the question into a standalone search query.

Example:

```text
Previous conversation:
"Who signed the contract?"
"John signed it."

Latest question:
"When?"

Standalone query:
"When did John sign the contract?"
```

### Final Answer

The final call sends:

- System instructions
- Conversation history
- Current question
- Top retrieved document chunks
- Source filenames and chunk indexes

The prompt tells the model to:

- Base the answer strictly on document context.
- Avoid guessing.
- State when the answer is not present.
- Keep the response concise.

---

## 15. Multi-Turn Chat

Angular stores the chat messages in `chatMessages`.

It sends:

```json
{
  "query": "When?",
  "history": [
    {
      "role": "user",
      "content": "Who signed the contract?"
    },
    {
      "role": "assistant",
      "content": "John signed it."
    }
  ],
  "documentIds": []
}
```

Chat history is browser-side only. It is not saved in a database.

A new chat clears the browser-side message array.

---

## 16. CancellationToken

A `CancellationToken` is a cancellation signal for stopping an operation cooperatively.

DocAI creates a timeout in `RagService.AskAsync()`:

```csharp
using var timeout =
    new CancellationTokenSource(AnswerTimeout);
```

The token is passed into the Semantic Kernel call:

```csharp
await _chatService.GetChatMessageContentAsync(
    chat,
    settings,
    cancellationToken: cancellationToken);
```

### Important Types

- `CancellationTokenSource`: creates and controls cancellation.
- `CancellationToken`: cancellation signal passed to operations.
- `Cancel()`: requests cancellation.
- `IsCancellationRequested`: indicates that cancellation was requested.
- `ThrowIfCancellationRequested()`: throws if cancellation was requested.

If the timeout expires, the Groq call observes cancellation and throws `OperationCanceledException`.

`CompleteAsync()` catches it and returns `null`, so the API returns:

```text
The AI service is currently unavailable. Please try again in a moment.
```

Cancellation:

- Prevents requests from waiting indefinitely.
- Releases waiting work and resources.
- Supports shutdown and client disconnection.
- Reduces unnecessary external API usage.

Cancellation is cooperative. It cannot forcibly stop synchronous code that ignores the token.

DocAI has a 25-second backend timeout and a 30-second frontend RxJS timeout.

---

## 17. Angular Data Flow

`UploadComponent` sends a chat question in this sequence:

1. It trims the question.
2. It copies previous chat messages into history.
3. It appends the user's message locally.
4. It calls `DocumentService.askQuestion()`.
5. It applies a 30-second timeout.
6. It displays the answer and source filenames.

`DocumentService` uses `HttpClient` with `withCredentials: true`.

RxJS:

- `BehaviorSubject` stores the document list.
- `combineLatest` combines documents with search text.
- `map` filters documents.
- `timeout` cancels the frontend HTTP wait.
- `finalize` restores the loading state.

---

## 18. Storage and Deployment

Current storage:

| Data | Storage |
|---|---|
| Users | SQLite |
| Document metadata | SQLite |
| Upload files | Local disk |
| Chunks and embeddings | JSON file |
| Chat history | Browser memory |

This is suitable for a portfolio or small deployment, but not horizontally scalable.

Render's free disk is not durable across instance restarts. A production design would use:

- PostgreSQL or Azure SQL for metadata.
- Azure Blob Storage for documents.
- Azure AI Search or PostgreSQL vectors for chunks.
- Redis or database storage for chat history.
- A durable queue and hosted worker for ingestion.

---

## 19. What Is RAG?

RAG means Retrieval-Augmented Generation.

The pipeline is:

```text
Question
  -> Question embedding
  -> Search relevant chunks
  -> Add chunks to prompt
  -> LLM generates answer
  -> Return answer and sources
```

RAG reduces hallucination by grounding generation in retrieved data. It does not guarantee that an answer is correct.

---

## 20. Interview Questions and Strong Answers

### What is RAG?

RAG is a process that retrieves relevant information and adds it to the LLM prompt before generating an answer. In DocAI, documents are extracted, chunked, embedded, searched through cosine similarity, and inserted into the Groq prompt.

### Why use chunking?

LLM context is limited and embedding an entire large document is inefficient. Chunking produces smaller text units that can be retrieved accurately. Overlap preserves context near chunk boundaries.

### What is an embedding?

An embedding is a fixed-length numeric vector representing text. It is used to compare semantic meaning rather than relying only on exact keywords.

### Why cosine similarity?

Cosine similarity compares the direction of vectors and is a standard measure for normalized text embeddings. It is less affected by text-vector magnitude than Euclidean distance in this use case.

### Why use Semantic Kernel?

Semantic Kernel gives the project an abstraction for chat completion and prompt orchestration. It allows the provider configuration to change without replacing the application's retrieval and chat logic.

### Why use Groq?

Groq provides a hosted OpenAI-compatible chat completion API. Groq hosts the language model, while the ASP.NET Core API controls retrieval and prompting.

### Is the ONNX embedding call an API call?

No. The model is loaded inside the API and run locally through ONNX Runtime. Azure Document Intelligence and Groq are external API calls.

### How is user isolation enforced?

The JWT provides the user ID. SQLite document queries filter by that ID, and download/delete operations verify that the document belongs to the authenticated user.

### How is chat context maintained?

Angular sends the latest browser-side chat messages with every RAG request. The backend rewrites ambiguous follow-up questions into standalone search queries, but it does not persist chat history.

### How does the system reduce hallucination?

It retrieves document chunks, places them in the prompt, and explicitly asks the model not to invent answers. It also returns source filenames. It still cannot guarantee factual correctness.

### How would you scale this?

I would use object storage for files, a hosted database or vector search system for chunks, a durable queue for document processing, multiple API workers, caching, and persistent chat storage. Embedding and retrieval would also be monitored by search quality metrics.

### What are the current limitations?

- Fire-and-forget `Task.Run()` processing.
- JSON chunk index.
- SQLite and local storage.
- Ephemeral Render disk.
- Chat history is not persisted.
- CORS is permissive.
- Embeddings are reprocessed on startup.
- OCR limits depend on Azure's configured tier.
- The similarity threshold is manually tuned.
- The local Tesseract setup depends on the `tessdata` folder.

Avoid claiming "zero-trust" or "scalable" unless these areas are redesigned and measured.
