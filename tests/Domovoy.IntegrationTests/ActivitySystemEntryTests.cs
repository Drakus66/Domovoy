// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.DbGateway.Endpoints;

using MongoDB.Bson;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The Activity Center's system source reads <c>ops_logs</c> as Serilog.Sinks.MongoDB 7 writes it. Reading the
/// format of older sink versions (<c>Timestamp</c>, exception as a string) made the source silently empty —
/// these documents are shaped after real ones from the dev stack.
/// </summary>
public class ActivitySystemEntryTests
{
    private static readonly DateTime At = new(2026, 12, 13, 10, 3, 57, 807, DateTimeKind.Utc);

    private static BsonDocument Doc(BsonValue exception, string level = "Warning") => new()
    {
        { "Level", level },
        { ActivityEndpoints.OpsLogTimeField, At },
        { "MessageTemplate", new BsonDocument("Text", "Could not read site location from the gateway") },
        { "RenderedMessage", "Could not read site location from the gateway" },
        { "Properties", new BsonDocument { { "Service", "plugin:commute-planner" }, { "Plugin", "commute-planner" } } },
        { "Exception", exception },
    };

    [Fact]
    public void Sink7Document_BecomesARowWithTimeServiceAndSeverity()
    {
        var entry = ActivityEndpoints.SystemEntry(Doc(new BsonDocument("_csharpnull", true)));

        Assert.Equal(At, entry.Timestamp);
        Assert.Equal("warn", entry.Severity);
        Assert.Equal("Could not read site location from the gateway", entry.Title);
        Assert.Equal("plugin:commute-planner", entry.Service);
        Assert.Null(entry.Detail);
    }

    [Fact]
    public void SerializedException_IsRenderedWithTypeTraceAndInner()
    {
        var exception = new BsonDocument
        {
            { "_t", new BsonArray { "Exception", "HttpRequestException" } },
            { "Message", "Connection refused (api-gateway:8080)" },
            { "StackTrace", "   at Socket.Connect()" },
            { "InnerException", new BsonDocument
                {
                    { "_t", "SocketException" }, { "Message", "Connection refused" }, { "StackTrace", "   at Inner()" },
                }
            },
        };

        var entry = ActivityEndpoints.SystemEntry(Doc(exception, "Error"));

        Assert.Equal("error", entry.Severity);
        Assert.Equal(
            "HttpRequestException: Connection refused (api-gateway:8080)\n   at Socket.Connect()\n ---> SocketException: Connection refused\n   at Inner()",
            entry.Detail);
    }

    [Fact]
    public void PluginPrintedTrace_IsShownAsThePluginWroteIt()
    {
        // PluginReportedException: the whole printed trace is the message, there is no stack trace of its own.
        const string printed = "System.Net.Http.HttpRequestException: Connection refused\n   at SettingsClient.GetHomeAsync()";
        var exception = new BsonDocument
        {
            { "_t", "PluginReportedException" }, { "Message", printed }, { "StackTrace", BsonNull.Value },
        };

        Assert.Equal(printed, ActivityEndpoints.SystemEntry(Doc(exception)).Detail);
    }

    [Fact]
    public void OlderDocuments_StillRead()
    {
        var legacy = new BsonDocument
        {
            { "Level", "Information" }, { "Timestamp", At }, { "RenderedMessage", "old" },
            { "Exception", "System.Exception: as text" },
        };

        var entry = ActivityEndpoints.SystemEntry(legacy);

        Assert.Equal(At, entry.Timestamp);
        Assert.Equal("info", entry.Severity);
        Assert.Equal("System.Exception: as text", entry.Detail);
    }
}
