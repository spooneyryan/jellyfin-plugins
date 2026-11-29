using System;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Jellyfin.Plugin.Kit.Api;

/// <summary>
/// For an action that reads <c>Request.Body</c> itself (an import): keeps MVC from reading a form out of the body
/// first, so the action gets the bytes as they were sent, whatever the <c>Content-Type</c>.
/// </summary>
/// <remarks>
/// MVC builds its value providers before it binds an action's parameters, the query-string ones included, and the form
/// value providers read the whole body when the request says it is a form. An export sent as
/// <c>application/x-www-form-urlencoded</c> (curl's default for <c>-d @file</c>) is then one form key over the form
/// reader's 2 KiB key limit and MVC answers its own 400; one sent as <c>multipart/form-data</c> is read into a form
/// and the action finds an empty body. This filter runs before model binding and removes the form value providers for
/// the action, so its other parameters still bind from the query string and the route.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class RawBodyAttribute : Attribute, IResourceFilter
{
    /// <inheritdoc />
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var factories = context.ValueProviderFactories;
        for (var i = factories.Count - 1; i >= 0; i--)
        {
            if (factories[i] is FormValueProviderFactory or FormFileValueProviderFactory or JQueryFormValueProviderFactory)
            {
                factories.RemoveAt(i);
            }
        }
    }

    /// <inheritdoc />
    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
