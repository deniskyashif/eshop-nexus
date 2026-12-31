using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NServiceBus.Persistence;
using NServiceBus.TransactionalSession;
using NServiceBus.Transport.RabbitMQ;

namespace EShop.Nexus;

internal static class DemoEndpoint
{
    public static void AddEndpoint<T>(this WebApplicationBuilder builder, string name, bool messaging = true)
        where T : DbContext
    {
        builder.AddDemoDefaults();
        builder.Services.AddHttpContextAccessor();
        var connection = builder.Configuration.GetConnectionString("eshop")
            ?? throw new InvalidOperationException("Start through EShop.AppHost.");
        builder.Services.AddDbContext<T>(options => options.UseNpgsql(connection));
        if (!messaging)
            return;

        var endpoint = new EndpointConfiguration(name);
        endpoint.UseSerialization<SystemJsonSerializer>();
        endpoint.EnableInstallers();
        endpoint.LimitMessageProcessingConcurrencyTo(1);
        var rabbitConnection = builder.Configuration["RABBITMQ_URI"]
            ?? throw new InvalidOperationException("The RabbitMQ URI is missing.");
        var rabbitManagementUrl = builder.Configuration["RabbitMQ:ManagementUrl"]
            ?? throw new InvalidOperationException("The RabbitMQ management URL is missing.");
        var transport = new RabbitMQTransport(
            RoutingTopology.Conventional(QueueType.Quorum),
            rabbitConnection)
        {
            TransportTransactionMode = TransportTransactionMode.ReceiveOnly,
            ManagementApiConfiguration = new(rabbitManagementUrl)
        };
        endpoint.UseTransport(transport);
        var persistence = endpoint.UsePersistence<SqlPersistence>();
        persistence.SqlDialect<SqlDialect.PostgreSql>()
            .JsonBParameterModifier(p => ((NpgsqlParameter)p).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb);
        persistence.ConnectionBuilder(() => new NpgsqlConnection(connection));
        persistence.EnableTransactionalSession();
        endpoint.EnableOutbox();
        builder.Services.AddNServiceBusEndpoint(endpoint);
    }

    public static async Task Initialize<T>(this WebApplication app, string schema) where T : DbContext
    {
        app.UseDomainErrors();
        app.MapHealthChecks("/health");
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<T>();
        // EnsureCreated checks the entire database. Each endpoint owns just one schema in the demo.
        var exists = await db.Database
            .SqlQuery<bool>($"SELECT EXISTS(SELECT FROM pg_namespace WHERE nspname = {schema}) AS \"Value\"")
            .SingleAsync();
        if (!exists)
            await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }

    public static void Join(this DbContext db, ISynchronizedStorageSession session)
    {
        var sql = session.SqlPersistenceSession();
        db.Database.SetDbConnection(sql.Connection);
        db.Database.UseTransaction(sql.Transaction);
    }

    public static async Task Begin(this DbContext db, ITransactionalSession session)
    {
        await session.Open(new SqlPersistenceOpenSessionOptions());
        db.Join(session.SynchronizedStorageSession);
    }

    public static T RequireRole<T>(this T route, AuthSettings auth, string role) where T : IEndpointConventionBuilder
    {
        if (auth.Enabled)
            route.RequireAuthorization(policy => policy.RequireRole(role));
        return route;
    }
}
