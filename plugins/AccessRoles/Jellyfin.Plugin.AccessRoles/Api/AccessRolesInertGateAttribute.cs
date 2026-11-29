using System;
using System.Linq;
using Jellyfin.Plugin.AccessRoles.Hosting;
using Jellyfin.Plugin.Kit.Api;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.AccessRoles.Api;

/// <summary>
/// Answers every action of Access Roles' controllers with 503 while the plugin is inert (the emergency stop at the
/// server's start, <see cref="AccessRolesInert"/>), before the controller is built, except the actions
/// marked <see cref="AllowWhileInertAttribute"/> (the admin page's script). For an administrator or an API key the
/// ProblemDetails carries the stop as its <c>inert</c> extension, so the page says which of the two is in effect; anyone
/// else (the anonymous <c>ClientScript</c>, a user's <c>Me</c>) gets only <see cref="StoppedMessage"/>, without the server's
/// paths. Runs right after the kit's ABI gate.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class AccessRolesInertGateAttribute : Attribute, IResourceFilter, IOrderedFilter
{
    /// <summary>The 503's text for a caller who is neither an administrator nor an API key.</summary>
    public const string StoppedMessage = "Access Roles is stopped.";

    /// <inheritdoc />
    public int Order => int.MinValue + 1;

    /// <inheritdoc />
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.HttpContext.RequestServices?.GetService<AccessRolesInert>() is not { } inert
            || context.ActionDescriptor.EndpointMetadata.OfType<AllowWhileInertAttribute>().Any())
        {
            return;
        }

        var caller = context.HttpContext.User;
        if (!caller.IsApiKey() && !caller.HasAdministratorRole())
        {
            context.Result = KitProblemDetails.Result(PluginErrorKind.Unavailable, StoppedMessage);
            return;
        }

        var result = KitProblemDetails.Result(PluginErrorKind.Unavailable, inert.Message);
        result.Value.Extensions["inert"] = inert.ToSummary();
        context.Result = result;
    }

    /// <inheritdoc />
    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
