using Microsoft.Data.Sqlite;
using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Infrastructure.Storage;

public sealed partial class SqliteSampleRepository
{
    private const string DriveSpaceSchema =
        """
        CREATE TABLE IF NOT EXISTS drive_space_samples (
          minute INTEGER NOT NULL,
          drive TEXT NOT NULL,
          label TEXT NOT NULL,
          total_bytes INTEGER NOT NULL,
          free_bytes INTEGER NOT NULL,
          PRIMARY KEY (drive, minute)
        ) WITHOUT ROWID;
        """;

    /// <summary>Stores one reading per drive per minute, and deletes readings older than <paramref name="pruneBefore"/>.</summary>
    public void SaveDriveSpaceSamples(IReadOnlyList<DriveSpaceSample> samples, DateTimeOffset? pruneBefore)
    {
        using SqliteConnection connection = CreateConnection();
        connection.Open();
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = DriveSpaceSchema;
        command.ExecuteNonQuery();

        command.CommandText = """
            INSERT OR REPLACE INTO drive_space_samples (minute, drive, label, total_bytes, free_bytes)
            VALUES ($minute, $drive, $label, $total, $free);
            """;
        SqliteParameter minute = command.Parameters.Add("$minute", SqliteType.Integer);
        SqliteParameter drive = command.Parameters.Add("$drive", SqliteType.Text);
        SqliteParameter label = command.Parameters.Add("$label", SqliteType.Text);
        SqliteParameter total = command.Parameters.Add("$total", SqliteType.Integer);
        SqliteParameter free = command.Parameters.Add("$free", SqliteType.Integer);
        command.Prepare();
        foreach (DriveSpaceSample sample in samples)
        {
            minute.Value = ToMinute(sample.TimestampUtc);
            drive.Value = sample.Drive;
            label.Value = sample.Label;
            total.Value = sample.TotalBytes;
            free.Value = sample.FreeBytes;
            command.ExecuteNonQuery();
        }

        if (pruneBefore is DateTimeOffset cutoff)
        {
            command.Parameters.Clear();
            command.CommandText = "DELETE FROM drive_space_samples WHERE minute < $cutoff;";
            command.Parameters.AddWithValue("$cutoff", ToMinute(cutoff));
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>Readings for every drive since <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<DriveSpaceSample> ReadDriveSpaceSamples(DateTimeOffset since)
    {
        if (!File.Exists(_databasePath))
        {
            return [];
        }

        using SqliteConnection connection = CreateConnection();
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = DriveSpaceSchema +
            "SELECT minute, drive, label, total_bytes, free_bytes FROM drive_space_samples WHERE minute >= $since ORDER BY minute;";
        command.Parameters.AddWithValue("$since", ToMinute(since));
        using SqliteDataReader reader = command.ExecuteReader();
        List<DriveSpaceSample> samples = [];
        while (reader.Read())
        {
            samples.Add(new DriveSpaceSample(DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0) * 60),
                reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4)));
        }

        return samples;
    }
}
