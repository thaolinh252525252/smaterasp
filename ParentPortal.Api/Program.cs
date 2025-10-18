var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// (tuỳ) tăng giới hạn multipart cho request lớn
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 1024L * 1024L * 300; // 300 MB
});

var app = builder.Build();

// BẬT Swagger cả Production để bạn truy cập /swagger
app.UseSwagger();
app.UseSwaggerUI();

app.UseStaticFiles(); // nếu muốn publish video file ra wwwroot/media
app.MapControllers();

app.Run();
