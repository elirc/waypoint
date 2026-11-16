using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Waypoint.Application.Abstractions;
using Waypoint.Infrastructure.Outbox;
using Waypoint.Infrastructure.Persistence;
using Waypoint.Infrastructure.Seeding;
using Waypoint.Infrastructure.Services;

namespace Waypoint.Infrastructure;

/// <summary>
/// For registrations that conventions cannot express (typed HttpClients, options, hosted services).
/// Implement in your module's folder with a public parameterless constructor; it is discovered automatically.
/// </summary>
public interface IModuleInstaller
{
    void Install(IServiceCollection services, IConfiguration configuration);
}

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, params Assembly[] extraAssemblies)
    {
        // Resolved lazily (per context), not captured here: test hosts and deployment tooling add configuration
        // sources after this method runs, and an eagerly-read connection string would miss them.
        services.AddDbContext<AppDbContext>((sp, options) =>
        {
            var connectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("Default");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("ConnectionStrings:Default is not configured.");
            }

            options
                .UseNpgsql(connectionString, npgsql => npgsql.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName))
                .UseSnakeCaseNamingConvention();
        });
        services.AddScoped<IAppDb>(sp => sp.GetRequiredService<AppDbContext>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddScoped<IFileStorage, LocalFileStorage>();
        services.AddSingleton<IEmailSender, EmailSender>();

        services.Configure<AppOptions>(configuration.GetSection("App"));
        services.Configure<EmailOptions>(configuration.GetSection("Email"));
        services.Configure<StorageOptions>(configuration.GetSection("Storage"));
        services.Configure<OutboxOptions>(configuration.GetSection("Outbox"));

        services.AddSingleton<OutboxDispatcher>();
        services.AddHostedService<OutboxWorker>();
        services.AddScoped<DatabaseInitializer>();

        Assembly[] assemblies = [typeof(IScoped).Assembly, typeof(DependencyInjection).Assembly, .. extraAssemblies];
        services.AddConventionServices(assemblies);
        foreach (var installerType in assemblies.SelectMany(a => a.GetTypes())
                     .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IModuleInstaller).IsAssignableFrom(t))
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            ((IModuleInstaller)Activator.CreateInstance(installerType)!).Install(services, configuration);
        }

        return services;
    }

    /// <summary>Registers every concrete <see cref="IScoped"/> class as itself and as each Waypoint interface it implements.</summary>
    public static IServiceCollection AddConventionServices(this IServiceCollection services, params Assembly[] assemblies)
    {
        foreach (var type in assemblies.Distinct().SelectMany(a => a.GetTypes())
                     .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } && typeof(IScoped).IsAssignableFrom(t))
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            services.AddScoped(type);
            foreach (var contract in type.GetInterfaces().Where(i =>
                         i != typeof(IScoped) && i != typeof(IUseCase) && i.Namespace?.StartsWith("Waypoint", StringComparison.Ordinal) == true))
            {
                services.AddScoped(contract, sp => sp.GetRequiredService(type));
            }
        }

        return services;
    }
}
