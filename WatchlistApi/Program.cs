using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using WatchlistApi.Controllers;
using WatchlistApi.Data;
using WatchlistApi.Models;
using WatchlistApi.Services.Correo;

var builder = WebApplication.CreateBuilder(args);

// Puerto fijo para que el cliente Blazor sepa siempre a donde apuntar
builder.WebHost.UseUrls("http://localhost:5250");

builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.PropertyNamingPolicy = null); // JSON en PascalCase, igual que el cliente

// Ruta ABSOLUTA y anclada a la carpeta del proyecto (donde vive este Program.cs),
// sin importar desde donde se ejecute "dotnet run" (terminal, IDE, etc.).
// Antes usabamos una ruta relativa ("watchlist.db"), que dependia del
// directorio de trabajo del proceso y podia terminar creando archivos
// .db distintos segun como se arrancara el backend.
var dbPath = Path.Combine(builder.Environment.ContentRootPath, "watchlist.db");
Console.WriteLine($"[WatchlistApi] Usando base de datos en: {dbPath}");

builder.Services.AddDbContext<AppDbContext>(opt =>
    opt.UseSqlite($"Data Source={dbPath}"));

// Identity: solo para gestionar usuarios/contraseñas (hashing, etc.).
// El registro/login los maneja AuthController a mano, generando un JWT propio
// no usamos los endpoints integrados de Identity (MapIdentityApi) porque sus
// reglas de cookies/tokens para SPA's son mas dificiles de controlar
builder.Services
  .AddIdentityCore<ApplicationUser>(options =>
  {
    options.SignIn.RequireConfirmedEmail = false;
    options.SignIn.RequireConfirmedAccount = false;
    options.Password.RequiredLength = 6; // razonable para desarrollo local

    // Bloqueo por cuenta: N fallos seguidos bloquean el login un rato (ver AuthController.Login).
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = AuthOpciones.MaxIntentosFallidos;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(AuthOpciones.MinutosBloqueo);
  })
  .AddEntityFrameworkStores<AppDbContext>();

// Limite de peticiones POR IP en los endpoints de autenticacion (capa 1 contra fuerza bruta).
// Se aplica con [EnableRateLimiting("login")] en AuthController. Al excederlo responde 429
// con un texto en español, que el cliente Blazor ya muestra tal cual en el formulario.
builder.Services.AddRateLimiter(options =>
{
  options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
  options.OnRejected = async (ctx, ct) =>
  {
    if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var espera))
      ctx.HttpContext.Response.Headers.RetryAfter = ((int)espera.TotalSeconds).ToString();

    ctx.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
    await ctx.HttpContext.Response.WriteAsync("Demasiados intentos. Espera un momento e inténtalo de nuevo.", ct);
  };

  // Login y registro: 10 peticiones por minuto por IP.
  options.AddPolicy("login", ctx =>
    RateLimitPartition.GetFixedWindowLimiter(
      ctx.Connection.RemoteIpAddress?.ToString() ?? "desconocida",
      _ => new FixedWindowRateLimiterOptions
      {
        PermitLimit = 10,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0
      }));
});

// Autenticacion por JWT Bearer
var jwtKey = builder.Configuration["Jwt:Key"]
  ?? throw new InvalidOperationException("Falta configurar Jwt:Key en appsettings.json");

builder.Services
  .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
  .AddJwtBearer(options =>
  {
    options.TokenValidationParameters = new TokenValidationParameters
    {
      ValidateIssuer = true,
      ValidIssuer = builder.Configuration["Jwt:Issuer"],
      ValidateAudience = true,
      ValidAudience = builder.Configuration["Jwt:Audience"],
      ValidateIssuerSigningKey = true,
      IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
      ValidateLifetime = true,
      ClockSkew = TimeSpan.Zero
    };

    // Sesiones REVOCABLES. El JWT es "sin estado" y dura 30 dias, asi que sin esto un token
    // robado o viejo seguiria sirviendo aunque se cambie la contraseña o se borre la cuenta.
    // Aqui se compara el sello de seguridad del token con el actual en la base de datos.
    // Un token sin sello (emitido antes de este cambio) se rechaza: obliga a iniciar sesion
    // una vez mas. Al rechazar, el cliente recibe 401 y vuelve solo a /login.
    options.Events = new JwtBearerEvents
    {
      OnTokenValidated = async ctx =>
      {
        var userId = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var selloDelToken = ctx.Principal?.FindFirstValue("stamp");

        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(selloDelToken))
        {
          ctx.Fail("Sesión sin sello de seguridad.");
          return;
        }

        var db = ctx.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        var selloActual = await db.Users.AsNoTracking()
          .Where(u => u.Id == userId)
          .Select(u => u.SecurityStamp)
          .FirstOrDefaultAsync();

        if (selloActual is null || selloActual != selloDelToken)
          ctx.Fail("Sesión revocada.");
      }
    };
  });

builder.Services.AddAuthorization();

// CORS abierto: valido para desarrollo local. Si algun dia se publica el backend
// a internet, esto deberia restringirse a los origenes reales del frontend.
builder.Services.AddCors(opt =>
    opt.AddPolicy("DevCors", p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

builder.Services.AddCorreo(builder.Configuration);

var app = builder.Build();

// Aplica automaticamente cualquier migracion pendiente al arrancar.
using (var scope = app.Services.CreateScope())
{
  var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
  db.Database.Migrate();
  await LimpiezaCatalogo.LimpiarAsync(db); // por si hay versiones viejas de titulos que nadie tiene
}

app.UseCors("DevCors");
app.UseRateLimiter();          // despues de CORS: asi hasta el 429 lleva las cabeceras CORS y el navegador lo deja leer

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();