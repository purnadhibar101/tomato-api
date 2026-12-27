using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace TomatoApi;

public sealed class ApiException(int statusCode, string code, string message, object? details = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public object? Details { get; } = details;
}

public static class ApiErrors
{
    public static IResult Json(int statusCode, string code, string message, object? details = null) =>
        Results.Json(
            new
            {
                error = new
                {
                    code,
                    message,
                    details = details ?? new { }
                }
            },
            statusCode: statusCode);
}

public sealed class JwtTokenService(IConfiguration config)
{
    private readonly string _secret = config["Jwt:Secret"]
        ?? throw new InvalidOperationException("Jwt:Secret is missing.");
    private readonly string _issuer = config["Jwt:Issuer"] ?? "TomatoApi";
    private readonly string _audience = config["Jwt:Audience"] ?? "TomatoClients";

    public string CreateToken(Guid userId, string role)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, role)
        };

        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: claims,
            expires: DateTime.UtcNow.AddDays(7),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public static Guid GetUserId(ClaimsPrincipal user)
    {
        var raw = user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue(JwtRegisteredClaimNames.Sub);

        if (!Guid.TryParse(raw, out var id))
            throw new ApiException(401, "UNAUTHORIZED", "Missing or invalid user token.");

        return id;
    }

    public static string GetRole(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Role)
        ?? throw new ApiException(401, "UNAUTHORIZED", "Missing role claim.");
}
