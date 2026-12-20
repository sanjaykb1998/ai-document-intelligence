using Azure;
using Azure.AI.DocumentIntelligence;
using DocAI.Api.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Connectors.Onnx;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();

var databasePath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "docai.db");
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={databasePath}"));

builder.Services.AddScoped<BlobService>();
builder.Services.AddScoped<DocumentTextService>();
builder.Services.AddScoped<DocumentChunkService>();
builder.Services.AddScoped<DocumentProcessorService>();
builder.Services.AddScoped<RagService>();

// Azure Document Intelligence reads scanned PDFs and images when both settings are configured; otherwise extraction is local.
var documentIntelligenceSettings = builder.Configuration.GetSection("DocumentIntelligence");
if (!string.IsNullOrWhiteSpace(documentIntelligenceSettings["Endpoint"]) &&
    !string.IsNullOrWhiteSpace(documentIntelligenceSettings["ApiKey"]))
{
    builder.Services.AddSingleton(new DocumentIntelligenceClient(
        new Uri(documentIntelligenceSettings["Endpoint"]!),
        new AzureKeyCredential(documentIntelligenceSettings["ApiKey"]!)));
}

// Semantic embeddings run in-process with all-MiniLM-L6-v2; without the model files the hashed fallback is used.
var embeddingModelPath = Path.Combine(builder.Environment.ContentRootPath, "EmbeddingModel", "model.onnx");
var embeddingVocabPath = Path.Combine(builder.Environment.ContentRootPath, "EmbeddingModel", "vocab.txt");
if (File.Exists(embeddingModelPath) && File.Exists(embeddingVocabPath))
{
#pragma warning disable SKEXP0070
    builder.Services.AddBertOnnxEmbeddingGenerator(
        embeddingModelPath,
        embeddingVocabPath,
        new BertOnnxOptions { PoolingMode = EmbeddingPoolingMode.Mean, NormalizeEmbeddings = true });
#pragma warning restore SKEXP0070
}

// Groq exposes an OpenAI-compatible API, so Semantic Kernel's OpenAI connector targets it directly.
var llmSettings = builder.Configuration.GetSection("Llm");
builder.Services.AddOpenAIChatCompletion(
    modelId: llmSettings["Model"] ?? "openai/gpt-oss-120b",
    endpoint: new Uri(llmSettings["BaseUrl"] ?? "https://api.groq.com/openai/v1"),
    apiKey: llmSettings["ApiKey"]);

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAngular",
        policy =>
        {
            policy.SetIsOriginAllowed(origin => true)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        });
});

//JWT authentication setup
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    var jwtSettings = builder.Configuration.GetSection("Jwt");
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtSettings["Issuer"],
        ValidAudience = jwtSettings["Audience"],
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(jwtSettings["Key"]))
    };

    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            if (context.Request.Cookies.TryGetValue("jwt", out var token) && !string.IsNullOrEmpty(token))
            {
                context.Token = token;
            }
            return Task.CompletedTask;
        }
    };
});

builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "DocAI API",
        Version = "v1"
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter your JWT token. Example: Bearer eyJhbGciOiJIUzI1NiIs..."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});


var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    var chunkService = scope.ServiceProvider.GetRequiredService<DocumentChunkService>();
    var processedDocuments = db.Documents
        .Where(document => document.Status == "Processed" && document.ExtractedText != null)
        .ToList();

    if (processedDocuments.Count > 0)
    {
        await chunkService.RebuildIndexAsync(processedDocuments);
    }
}

// Configure the HTTP request pipeline.
app.UseSwagger();
app.UseSwaggerUI();

app.UseCors("AllowAngular");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
