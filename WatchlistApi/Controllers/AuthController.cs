using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using WatchlistApi.Data;
using WatchlistApi.Models;

namespace WatchlistApi.Controllers;

public record RegisterRequest(string Email, string Password);
public record LoginRequest(string Email, string Password);
public record AuthResponse(string Token, string Email);

/// <summary>Valores compartidos entre AuthController y Program.cs (la configuracion de Identity).</summary>
public static class AuthOpciones
{
  public const int MaxIntentosFallidos = 5;
  public const int MinutosBloqueo = 15;
}

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
  private const string MensajeCredenciales = "Correo o contraseña incorrectos.";
  private static readonly string MensajeBloqueo =
    $"Demasiados intentos fallidos. Tu cuenta quedó bloqueada {AuthOpciones.MinutosBloqueo} minutos.";

  private readonly UserManager<ApplicationUser> _userManager;
  private readonly AppDbContext _db;
  private readonly IConfiguration _config;

  public AuthController(UserManager<ApplicationUser> userManager, AppDbContext db, IConfiguration config)
  {
    _userManager = userManager;
    _db = db;
    _config = config;
  }

  [HttpPost("register")]
  [EnableRateLimiting("login")] // limite por IP (ver Program.cs)
  public async Task<ActionResult<AuthResponse>> Register(RegisterRequest request)
  {
    var usuarioExistente = await _userManager.FindByEmailAsync(request.Email);
    if (usuarioExistente is not null)
      return BadRequest("Ya existe una cuenta con ese correo.");

    var usuario = new ApplicationUser { UserName = request.Email, Email = request.Email };
    var resultado = await _userManager.CreateAsync(usuario, request.Password);

    if (!resultado.Succeeded)
      return BadRequest(string.Join(" ", resultado.Errors.Select(e => e.Description)));

    // Le asigna a esta cuenta nueva cualquier dato que hubiera quedado
    // "sin dueño" (de antes de que existiera el login).
    await ReclamarDatosHuerfanosAsync(usuario.Id);

    var token = GenerarToken(usuario);
    return Ok(new AuthResponse(token, usuario.Email!));
  }

  [HttpPost("login")]
  [EnableRateLimiting("login")] // capa 1: limite por IP (ver Program.cs)
  public async Task<ActionResult<AuthResponse>> Login(LoginRequest request)
  {
    var usuario = await _userManager.FindByEmailAsync(request.Email);
    if (usuario is null)
      return Unauthorized(MensajeCredenciales);

    // Cuentas creadas antes de activar el bloqueo: asegura que cuenten los fallos.
    if (!usuario.LockoutEnabled)
      await _userManager.SetLockoutEnabledAsync(usuario, true);

    // Capa 2: bloqueo por cuenta. Si esta bloqueada ni siquiera se revisa la contraseña
    // (asi un atacante tampoco puede seguir probando mientras dura el bloqueo).
    if (await _userManager.IsLockedOutAsync(usuario))
      return StatusCode(StatusCodes.Status429TooManyRequests, MensajeBloqueo);

    var passwordValido = await _userManager.CheckPasswordAsync(usuario, request.Password);
    if (!passwordValido)
    {
      await _userManager.AccessFailedAsync(usuario); // suma un fallo; al llegar al maximo bloquea

      if (await _userManager.IsLockedOutAsync(usuario))
        return StatusCode(StatusCodes.Status429TooManyRequests, MensajeBloqueo);

      return Unauthorized(MensajeCredenciales);
    }

    await _userManager.ResetAccessFailedCountAsync(usuario); // un acierto reinicia el contador

    var token = GenerarToken(usuario);
    return Ok(new AuthResponse(token, usuario.Email!));
  }

  private async Task ReclamarDatosHuerfanosAsync(string userId)
  {
    // Las tablas viejas ya no existen: solo queda el historial sin dueño.
    var historial = await _db.HistorialVistos.Where(h => h.UserId == null).ToListAsync();
    foreach (var h in historial) h.UserId = userId;
    await _db.SaveChangesAsync();
  }

  private string GenerarToken(ApplicationUser usuario)
  {
    var claims = new List<Claim>
    {
      new Claim(ClaimTypes.NameIdentifier, usuario.Id),
      new Claim(ClaimTypes.Email, usuario.Email ?? ""),
      // Sello de seguridad: Program.cs lo compara en CADA peticion con el de la base.
      // Si cambia (nueva contraseña) o la cuenta se borra, este token deja de servir.
      new Claim("stamp", usuario.SecurityStamp ?? "")
    };

    var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_config["Jwt:Key"]!));
    var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

    var token = new JwtSecurityToken(
      issuer: _config["Jwt:Issuer"],
      audience: _config["Jwt:Audience"],
      claims: claims,
      expires: DateTime.UtcNow.AddDays(30),
      signingCredentials: creds
    );

    return new JwtSecurityTokenHandler().WriteToken(token);
  }
}