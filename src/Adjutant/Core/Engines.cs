namespace Adjutant;

/// <summary>
/// Managed databases. Defaults are tuned for small servers; every flag scales with the memory limit. Health checks go over
/// the network on purpose: while initialising, the official images run a temporary server that only answers locally.
/// </summary>
public sealed record Engine(string Id, string Title, string Image, int Port, string DataPath, string Health, Func<int, string> Command, string[] Env, string Url, string Dump, string Restore, int MemoryMb, string Extension)
{
    public static readonly IReadOnlyDictionary<string, Engine> All = new Engine[]
    {
        new("postgres", "PostgreSQL", "postgres:17-alpine", 5432, "/var/lib/postgresql/data", "pg_isready -q -h 127.0.0.1 -U $POSTGRES_USER -d $POSTGRES_DB",
            mb => $"postgres -c shared_buffers={mb / 4}MB -c effective_cache_size={mb * 3 / 4}MB -c maintenance_work_mem={Math.Max(16, mb / 16)}MB -c work_mem=4MB -c max_connections=100 -c wal_compression=on -c random_page_cost=1.1 -c jit=off",
            ["POSTGRES_USER={user}", "POSTGRES_PASSWORD={password}", "POSTGRES_DB={name}"], "postgresql://{user}:{password}@{host}:{port}/{name}",
            "pg_dump -U $POSTGRES_USER -d $POSTGRES_DB -Fc", "pg_restore -U $POSTGRES_USER -d $POSTGRES_DB --clean --if-exists --no-owner", 256, "dump"),
        new("mysql", "MySQL", "mysql:8.4", 3306, "/var/lib/mysql", "mysqladmin ping -h 127.0.0.1 -u$MYSQL_USER -p$MYSQL_PASSWORD --silent",
            mb => $"mysqld --innodb-buffer-pool-size={mb / 3}M --performance-schema=OFF --max-connections=80 --skip-log-bin",
            ["MYSQL_USER={user}", "MYSQL_PASSWORD={password}", "MYSQL_DATABASE={name}", "MYSQL_ROOT_PASSWORD={password}"], "mysql://{user}:{password}@{host}:{port}/{name}",
            "mysqldump -uroot -p$MYSQL_ROOT_PASSWORD --single-transaction --routines $MYSQL_DATABASE", "mysql -uroot -p$MYSQL_ROOT_PASSWORD $MYSQL_DATABASE", 512, "sql"),
        new("mariadb", "MariaDB", "mariadb:11.4", 3306, "/var/lib/mysql", "healthcheck.sh --connect --innodb_initialized",
            mb => $"mariadbd --innodb-buffer-pool-size={mb / 3}M --performance-schema=OFF --max-connections=80",
            ["MARIADB_USER={user}", "MARIADB_PASSWORD={password}", "MARIADB_DATABASE={name}", "MARIADB_ROOT_PASSWORD={password}"], "mysql://{user}:{password}@{host}:{port}/{name}",
            "mariadb-dump -uroot -p$MARIADB_ROOT_PASSWORD --single-transaction --routines $MARIADB_DATABASE", "mariadb -uroot -p$MARIADB_ROOT_PASSWORD $MARIADB_DATABASE", 256, "sql"),
        new("redis", "Valkey (Redis)", "valkey/valkey:8-alpine", 6379, "/data", "valkey-cli -a $REDIS_PASSWORD --no-auth-warning ping | grep -q PONG",
            mb => $"sh -c 'exec valkey-server --requirepass \"$REDIS_PASSWORD\" --maxmemory {mb * 3 / 4}mb --maxmemory-policy noeviction --save 300 10 --appendonly no'",
            ["REDIS_PASSWORD={password}"], "redis://:{password}@{host}:{port}",
            "valkey-cli -a $REDIS_PASSWORD --no-auth-warning SAVE >/dev/null && cat /data/dump.rdb", "", 64, "rdb"),
        new("mongodb", "MongoDB", "mongo:8", 27017, "/data/db", "mongosh --quiet --host $(hostname -i | cut -d' ' -f1) --eval 'db.runCommand({ping:1}).ok' | grep -q 1",
            mb => $"mongod --wiredTigerCacheSizeGB {Math.Max(0.25, mb / 2048.0):0.##}",
            ["MONGO_INITDB_ROOT_USERNAME={user}", "MONGO_INITDB_ROOT_PASSWORD={password}", "MONGO_INITDB_DATABASE={name}"], "mongodb://{user}:{password}@{host}:{port}/{name}?authSource=admin",
            "mongodump --quiet --archive -u $MONGO_INITDB_ROOT_USERNAME -p $MONGO_INITDB_ROOT_PASSWORD --authenticationDatabase admin", "mongorestore --quiet --archive --drop -u $MONGO_INITDB_ROOT_USERNAME -p $MONGO_INITDB_ROOT_PASSWORD --authenticationDatabase admin", 512, "archive"),
    }.ToDictionary(e => e.Id);
}
