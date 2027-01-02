using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Refund.DataModel;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Relay.Pages;
using Relay.Services;

namespace Relay.Controllers;

/// <summary>
/// Controller handling all authentication-related HTTP endpoints including login, logout,
/// single sign-on (SSO), and user registration. The SSO callback itself is handled by the
/// OpenID Connect scheme that <see cref="RelayAuthentication.AddRelaySso"/> registers.
/// </summary>
public class AuthenticationController : ControllerBase
{
    private readonly SsoConfiguration sso;
    private readonly IHttpContextAccessor httpContextAccessor;
    private readonly DataManager dataManager;
    private readonly SecurityTokenService tokenService;
    private readonly SetupLink setupLink;

    /// <summary>
    /// Gets the current HTTP context from the accessor.
    /// </summary>
    private HttpContext httpContext => httpContextAccessor.HttpContext;

    public AuthenticationController(SsoConfiguration sso,
                                    IHttpContextAccessor httpContextAccessor,
                                    DataManager dataManager,
                                    SecurityTokenService tokenService,
                                    SetupLink setupLink)
    {
        this.sso = sso;
        this.httpContextAccessor = httpContextAccessor;
        this.dataManager = dataManager;
        this.tokenService = tokenService;
        this.setupLink = setupLink;
    }

    /// <summary>
    /// Processes a local login request with username and password.
    /// </summary>
    /// <param name="request">The login request containing username, password, and remember me flag</param>
    /// <returns>Success response if login succeeds, unauthorized if credentials are invalid</returns>
    [HttpPost]
    [Route("/process-login")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Login([FromForm] LoginRequest request)
    {
        var user = dataManager.FindUser(request.Username);

        if (user == null || !Refund.DataModel.User.VerifyPassword(request.Password, user.PasswordHash))
            return Unauthorized();

        var props = new AuthenticationProperties
        {
            IsPersistent = request.RememberMe,
            ExpiresUtc = DateTimeOffset.UtcNow.Add(RelayAuthentication.SessionLifetime),
        };

        await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                                      RelayAuthentication.CreatePrincipal(user.Username), props);

        return Ok(new { success = true });
    }

    /// <summary>
    /// Sends the browser to the identity provider. It returns to the SSO callback, which signs the user in.
    /// </summary>
    [HttpGet]
    [Route("/start-sso")]
    public async Task<IActionResult> StartSso()
    {
        if (!sso.Enabled)
            return Redirect("/login");
        if (await RelayAuthentication.ProviderConfiguration(httpContext) == null)
            return Redirect("/login?error=sso");
        return Challenge(new AuthenticationProperties { RedirectUri = "/" }, RelayAuthentication.SsoScheme);
    }

    /// <summary>
    /// Ends the Relay session. With SSO, also ends the provider session when the provider supports it.
    /// </summary>
    [HttpGet]
    [Route("/process-logout")]
    public async Task<IActionResult> ProcessLogout()
    {
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        // Without an end-session endpoint in the provider's discovery document, only the Relay session ends.
        if (sso.Enabled && !string.IsNullOrEmpty((await RelayAuthentication.ProviderConfiguration(httpContext))?.EndSessionEndpoint))
            return SignOut(RelayAuthentication.SsoScheme);

        return Redirect("/login");
    }

    /// <summary>
    /// Processes a user registration request, creating a new user if all validations pass.
    /// Requires a valid security token that is consumed when used (can only be used once).
    /// </summary>
    /// <param name="request">The registration request containing user details and security token</param>
    /// <returns>Success response if registration succeeds, error response with message if it fails</returns>
    [HttpPost]
    [Route("/register")]
    [IgnoreAntiforgeryToken]
    public async Task<ActionResult<RegistrationResponse>> Register([FromBody] RegistrationRequest request)
    {
        try
        {
            // This controller isn't an [ApiController], so the request's annotations are checked here. Validate before
            // using the token, so a rejected form doesn't spend it.
            var invalid = new List<ValidationResult>();
            if (request == null || !Validator.TryValidateObject(request, new ValidationContext(request), invalid, validateAllProperties: true))
            {
                return BadRequest(new RegistrationResponse
                {
                    Success = false,
                    Message = request == null ? "Missing registration details" : string.Join(" ", invalid.Select(r => r.ErrorMessage))
                });
            }

            var isFirstUser = !dataManager.Users.Any();

            // Every account needs a token; the first one's comes from the setup link Relay issues at startup.
            if (!await tokenService.ValidateAndUseToken(request.SecurityToken))
            {
                return BadRequest(new RegistrationResponse
                {
                    Success = false,
                    Message = "Invalid or expired security token"
                });
            }

            // Check for existing username
            if (dataManager.Users.Any(u => u.Username.Equals(request.Username, StringComparison.OrdinalIgnoreCase)))
            {
                return BadRequest(new RegistrationResponse
                {
                    Success = false,
                    Message = "Username already exists"
                });
            }

            // Check for existing email
            if (dataManager.Users.Any(u => u.Email.Equals(request.Email, StringComparison.OrdinalIgnoreCase)))
            {
                return BadRequest(new RegistrationResponse
                {
                    Success = false,
                    Message = "Email already exists"
                });
            }

            // Create new user — first user gets Admin role, same as SSO flow
            await dataManager.CreateUser(new User
            {
                Username = request.Username,
                Name = request.Name,
                Email = request.Email,
                PasswordHash = Refund.DataModel.User.HashPassword(request.Password),
                Role = isFirstUser ? UserRole.Admin : UserRole.User
            });
            if (isFirstUser)
                setupLink.Delete();

            return Ok(new RegistrationResponse 
            { 
                Success = true,
                Message = "Registration successful"
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new RegistrationResponse 
            { 
                Success = false,
                Message = "Registration failed: " + ex.Message
            });
        }
    }
}

/// <summary>
/// Data transfer object for login requests.
/// </summary>
public class LoginRequest
{
    /// <summary>
    /// Username for authentication.
    /// </summary>
    public string Username { get; set; }
    
    /// <summary>
    /// Password for authentication.
    /// </summary>
    public string Password { get; set; }
    
    /// <summary>
    /// Flag indicating whether the user should remain logged in after browser session ends.
    /// </summary>
    public bool RememberMe { get; set; }
}