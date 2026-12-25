using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;

namespace VSGlobe;

/// <summary>Keeps the far land of one world on the player's own computer, like the game does with the map.</summary>
public sealed class FarStore : SQLiteDBConnection
{
    public override string DBTypeCode => "far land";

    public FarStore(ILogger logger) : base(logger) { }

    /// <summary>The game has a method of its own for this, but not the same one in every version.</summary>
    public override void OnOpened()
    {
        if (IsReadOnly) return;
        using var command = sqliteConn.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS section (key INTEGER PRIMARY KEY, data BLOB NOT NULL);"
            + "CREATE TABLE IF NOT EXISTS climate (key INTEGER PRIMARY KEY, value INTEGER NOT NULL);";
        command.ExecuteNonQuery();
    }

    public List<long> Keys()
    {
        lock (transactionLock)
        {
            using var command = sqliteConn.CreateCommand();
            command.CommandText = "SELECT key FROM section";
            using var reader = command.ExecuteReader();
            var keys = new List<long>();
            while (reader.Read()) keys.Add(reader.GetInt64(0));
            return keys;
        }
    }

    public Dictionary<long, int> Climate()
    {
        lock (transactionLock)
        {
            using var command = sqliteConn.CreateCommand();
            command.CommandText = "SELECT key, value FROM climate";
            using var reader = command.ExecuteReader();
            var points = new Dictionary<long, int>();
            while (reader.Read()) points[reader.GetInt64(0)] = reader.GetInt32(1);
            return points;
        }
    }

    public byte[] Load(long key)
    {
        lock (transactionLock)
        {
            using var command = sqliteConn.CreateCommand();
            command.CommandText = "SELECT data FROM section WHERE key = @key";
            command.Parameters.AddWithValue("@key", key);
            return command.ExecuteScalar() as byte[];
        }
    }

    public void Save(IEnumerable<(long Key, byte[] Data)> sections, IEnumerable<KeyValuePair<long, int>> climate)
    {
        lock (transactionLock)
        {
            using var transaction = sqliteConn.BeginTransaction();
            void Put(string table, string column, long key, object value)
            {
                using var command = sqliteConn.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"INSERT OR REPLACE INTO {table} (key, {column}) VALUES (@key, @value)";
                command.Parameters.AddWithValue("@key", key);
                command.Parameters.AddWithValue("@value", value);
                command.ExecuteNonQuery();
            }
            foreach (var (key, data) in sections) Put("section", "data", key, data);
            foreach (var (key, value) in climate) Put("climate", "value", key, value);
            transaction.Commit();
        }
    }
}
