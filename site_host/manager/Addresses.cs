using System.Text.RegularExpressions;

/// <summary>Rules for addresses, and what the user should know about them.</summary>
static partial class Addresses
{
    public static Address Parse(string? host, string? path)
    {
        var h = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (h != Address.AnyHost && !Cloudflare.IsHostname(h))
            throw new SiteException("Enter a name such as shop.example.com, without https:// in front.");
        var p = "/" + (path ?? "").Trim().Trim('/').ToLowerInvariant();
        if (p == "/") return new Address(h, "");
        if (p.Length > 80 || !PathPattern().IsMatch(p))
            throw new SiteException("A folder name can hold small letters, digits, dashes and dots, such as /luckywheel.");
        if (p.StartsWith("/cdn-cgi")) throw new SiteException("Cloudflare uses /cdn-cgi itself, so a site cannot live there.");
        return new Address(h, p);
    }

    /// <summary>Another site that already has exactly this address.</summary>
    public static Site? Holder(Registry registry, Address address) =>
        registry.Sites.FirstOrDefault(s => s.Addresses.Contains(address));

    /// <summary>The site at the top of the same hostname, which shares its visitors' browser storage.</summary>
    public static Site? Neighbour(Registry registry, Address address, string? except = null) =>
        address.Path == "" ? null : registry.Sites.FirstOrDefault(s => s.Id != except && s.Addresses.Contains(address with { Path = "" }));

    /// <summary>Why the site at the top of the hostname would lose something, or null when the folder is free.</summary>
    public static string? Clash(Registry registry, Address address, string? except = null)
    {
        if (Neighbour(registry, address, except) is not { Current.Facts: { } facts } site) return null;
        var first = address.Path.Split('/')[1];
        if (facts.Pages.Contains(first, StringComparer.OrdinalIgnoreCase))
            return $"{site.Name} already uses {address.Host}/{first} itself. Visitors would get the new site there instead.";
        if (facts.ApiPaths.Contains(first, StringComparer.OrdinalIgnoreCase))
            return $"The API of {site.Name} has addresses that start with /{first}. If it is used through {address.Host}, those calls would reach the new site instead.";
        return null;
    }

    /// <summary>Tells when the uploaded files expect another address than the one they are served at. What to type is between backticks.</summary>
    public static string? Misfit(Release? release, Address address)
    {
        if (release?.Facts is not { BuiltFor: { } builtFor } facts || builtFor == address.Path) return null;
        var place = builtFor == "" ? "the top of an address" : $"the folder {builtFor}";
        var path = address.Path + "/";
        var rebuild = facts.Builder switch
        {
            "Vite" => $"Build it again with `npx vite build --base={path}` If it uses a router, give that the same base.",
            "Create React App" => $"Build it again with `PUBLIC_URL={address.Path} npm run build` If it uses a router, give that the same basename.",
            "Next.js" => $"Build it again with this in next.config `basePath: \"{address.Path}\"`",
            "Nuxt" => $"Build it again with `NUXT_APP_BASE_URL={path} npm run generate`",
            "SvelteKit" => $"Build it again with this under kit in svelte.config.js `paths: {{ base: \"{address.Path}\" }}`",
            "Astro" => $"Build it again with `npx astro build --base {address.Path}`",
            _ => null,
        };
        // Pages that take their addresses from <base>, or are plain HTML, are adjusted while they are sent.
        if (rebuild is not null)
            return $"This {facts.Builder} build was made for {place}, so it will not work properly at {address}. {rebuild}";
        if (facts.HardCoded.Length > 0)
            return $"This site was made for {place}. Its pages are adjusted for {address}, but its scripts ask for files at fixed addresses that will be missing there: {string.Join(", ", facts.HardCoded.Take(3))}{(facts.HardCoded.Length > 3 ? " and more" : "")}.";
        return null;
    }

    /// <summary>One label below the domain is what Cloudflare's free certificate covers.</summary>
    public static string? CertificateNote(Registry registry, Address address)
    {
        if (address.Host == Address.AnyHost) return null;
        var parent = address.Host[(address.Host.IndexOf('.') + 1)..];
        return registry.Sites.SelectMany(s => s.Addresses).Select(a => a.Host).Any(h => h != Address.AnyHost && parent.EndsWith("." + h))
            ? $"{address.Host} is two steps below your domain. Cloudflare's free certificate covers only one, so browsers would refuse it."
            : null;
    }

    [GeneratedRegex(@"^(?:/[a-z0-9][a-z0-9._\-]*){1,4}$")] private static partial Regex PathPattern();
}
