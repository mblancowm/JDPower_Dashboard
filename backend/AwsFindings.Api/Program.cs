using AwsFindings.Api.Services;
using AwsFindings.Api.Data;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = builder.Configuration.GetValue<long>("MaxUploadBytes", 2L * 1024 * 1024 * 1024);
});

builder.Services.AddControllers();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<SqlConnectionFactory>();
builder.Services.AddCors(options => options.AddPolicy("AngularDevelopment", policy =>
    policy.WithOrigins("http://localhost:4200", "https://localhost:4200")
        .AllowAnyHeader()
        .AllowAnyMethod()));
builder.Services.AddSingleton<ImportQueue>();
builder.Services.AddHostedService<FindingsImportWorker>();
builder.Services.AddSingleton<WorkbookImportQueue>();
builder.Services.AddHostedService<WorkbookImportWorker>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseCors("AngularDevelopment");
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();
app.MapFallbackToFile("index.html");

app.Run();
