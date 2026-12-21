using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Mcp;

namespace LLATIA.Services.Agent;

public sealed record AgentMcpConnectionUpdate(string Id, string Transport, string? Command = null,
    IReadOnlyList<string>? Args = null, string? Url = null, IReadOnlyDictionary<string,string>? Env = null,
    IReadOnlyDictionary<string,string>? Headers = null);
public sealed record AgentMcpConnectionView(string Id, string Name, string Transport, string? Command,
    IReadOnlyList<string> Args, string? Url, bool Enabled);

public sealed partial class AgentSettingsGateway
{
    public async Task<IReadOnlyList<AgentMcpConnectionView>> GetMcpConnectionsAsync(CancellationToken cancellationToken = default)
        => (await new McpConfigurationLoader(_home).LoadAsync(cancellationToken).ConfigureAwait(false))
            .Select(server=>new AgentMcpConnectionView(server.Name,server.Name,server.IsHttp?"http":"stdio",
                server.Command,server.Arguments,server.Url?.ToString(),server.Enabled)).ToArray();

    public async Task SaveMcpConnectionAsync(AgentMcpConnectionUpdate update, CancellationToken cancellationToken = default)
    {
        if(!McpServerNamePattern().IsMatch(update.Id))throw new ArgumentException("Use 1–64 ASCII letters, digits, hyphens or underscores for the MCP id.");
        if(update.Transport is not ("stdio" or "http" or "sse"))throw new ArgumentException("Unsupported MCP transport.");
        var args=update.Args??[];
        if(args.Count>256 || args.Any(arg=>arg is null||arg.Length>8192||arg.Any(char.IsControl)))throw new ArgumentException("Invalid MCP arguments.");
        var value=new Dictionary<string,object?> { ["enabled"]=true };
        if(update.Transport=="stdio")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(update.Command);
            if(update.Command.Any(char.IsControl))throw new ArgumentException("Invalid MCP command.");
            value["command"]=update.Command.Trim();value["args"]=args;value["env"]=update.Env??new Dictionary<string,string>();
        }
        else
        {
            if(!Uri.TryCreate(update.Url,UriKind.Absolute,out var uri)||uri.Scheme is not ("http" or "https")||uri.UserInfo.Length>0)throw new ArgumentException("Use an HTTP or HTTPS MCP URL without embedded credentials.");
            value["url"]=uri.AbsoluteUri;value["headers"]=update.Headers??new Dictionary<string,string>();
        }
        await WithWriteLockAsync(async()=>{
            if((await GetMcpServersAsync(cancellationToken).ConfigureAwait(false)).Any(server=>server.Name.Equals(update.Id,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("An MCP server with this id already exists.");
            await _config.SetAsync("mcp_servers."+update.Id,value,cancellationToken).ConfigureAwait(false);
        },cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("mcp_servers");
    }
}
