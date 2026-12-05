using CougarConnect.Components;
using CougarConnect.Components.Account;
using CougarConnect.Data;
using CougarConnect.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddTransient<IEmailSender, EmailSender>();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityUserAccessor>();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
builder.Services.Configure<SupabaseOptions>(builder.Configuration.GetSection("Supabase"));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("Email"));
builder.Services.AddHttpClient<SupabaseService>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

// Email confirmation is not required to sign in. The app's only configured SMTP sender is a
// shared credential that can't be rotated, so confirmation mail can't be reliably delivered;
// requiring it would lock every self-registered user out. Registrants are signed in directly
// (see Register.razor), and existing unconfirmed accounts can now log in too.
builder.Services.AddIdentityCore<ApplicationUser>(options => options.SignIn.RequireConfirmedAccount = false)
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityEmailSender>();

var app = builder.Build();

// Apply any pending EF Core migrations at startup so a freshly provisioned database
// (e.g. the Supabase Postgres instance behind a new deployment) gets the Identity schema
// without a manual step. Guarded by IsRelational() so it's a no-op under the in-memory
// provider the integration tests swap in, which doesn't support migrations.
//
// If the database is unreachable (e.g. the free Supabase project is paused), log it and keep
// starting instead of crashing: a crash-looping container shows on Render as an endless
// "waking up" page and hides the real cause. Pages that need the database then fail with the
// normal error page, and the log names the problem. Migrations and seeding are separate
// try blocks so the log says which step failed; seeding is skipped if migrations failed.
var migrated = false;
try
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    if (db.Database.IsRelational())
    {
        db.Database.Migrate();
    }

    migrated = true;
}
catch (Exception ex)
{
    app.Logger.LogCritical(ex,
        "Startup: database migrations failed; the app is starting anyway, so pages that need the database will fail. " +
        "See the exception below (unreachable host, paused Supabase project, or a bad migration).");
}

if (migrated)
{
    try
    {
        // Seed the demo account so the live demo is usable without registering (no-op unless
        // DemoData:Seed is set — so it never runs during tests or ordinary local dev).
        await DemoDataSeeder.SeedAsync(app.Services, app.Configuration, app.Logger);
    }
    catch (Exception ex)
    {
        app.Logger.LogCritical(ex, "Startup: demo data seeding failed; the app is starting without the demo account.");
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

// Show the friendly /not-found page for unmatched URLs. The built-in re-execute keeps the 404
// status, so clients and crawlers still see a real "not found". It would also rewrite every
// other empty 4xx/5xx, so the middleware below switches the status pages off again unless the
// final response is a 404 to a GET/HEAD (re-running a POST against /not-found would turn the
// 404 into an antiforgery 400, and a 405 should stay a 405).
app.UseStatusCodePagesWithReExecute("/not-found");
app.Use(async (context, next) =>
{
    await next();
    if (context.Response.StatusCode != StatusCodes.Status404NotFound ||
        !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
    {
        context.Features.Get<IStatusCodePagesFeature>()!.Enabled = false;
    }
});

app.UseHttpsRedirection();

app.UseStaticFiles();
app.UseAntiforgery();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

app.Run();

public partial class Program { }
