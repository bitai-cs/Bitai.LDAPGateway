// Spike S2/S2b: behaviour of create / set-password / disable / delete against the real directory (Samba AD) through the SAME
// code path the gateway uses (BitaiLdapHelperProvider + Novell adapter). Attributes are read back with an independent raw LDAP
// client (System.DirectoryServices.Protocols). Only objects named spk_s2_* inside the test OU are created and removed.
using System.DirectoryServices.Protocols;
using System.Net;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Infrastructure.Options;
using Bitai.LDAPGateway.Infrastructure.Services;
using Bitai.LDAPHelper.LdapAdapters.Novell;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

public static class S2
{
    public static async Task RunAsync(IConfiguration config)
    {
        var host = config["Ad:Host"]!;
        var upn = config["Ad:User"]!;
        var pwd = config["Ad:Password"]!;
        var baseDn = config["Ad:BaseDn"]!;
        var ou = config["Ad:TestOu"]!;

        // Same shape as the gateway Development profile (profile BITAIVA); account = the test service account.
        var profile = new LdapServerProfileOption
        {
            ProfileId = "BITAIVA",
            Server = host,
            DefaultDomainName = "BITAIVA",
            BindAccountName = config["Ad:BindAccountName"] ?? upn,
            BindAccountPassword = pwd,
            ConnectionTimeout = 10,
            HealthCheckPingTimeout = 20,
            Port = "Default",
            UseSSL = true,
            BaseDN = baseDn,
            PortForGlobalCatalog = "Default",
            UseSSLforGlobalCatalog = false,
            BaseDNforGlobalCatalog = "DC=bitai,DC=com"
        };
        var provider = new BitaiLdapHelperProvider(NullLogger<BitaiLdapHelperProvider>.Instance, new NovellLdapConnectionFactoryAdapter());

        LdapConnection Raw()
        {
            var c = new LdapConnection(new LdapDirectoryIdentifier(host, 636));
            c.SessionOptions.SecureSocketLayer = true;
            c.SessionOptions.VerifyServerCertificate = (_, _) => true;
            c.SessionOptions.ProtocolVersion = 3;
            c.AuthType = AuthType.Basic;
            c.Credential = new NetworkCredential(upn, pwd);
            c.Bind();
            return c;
        }

        Dictionary<string, string>? Read(string sam)
        {
            using var c = Raw();
            var req = new SearchRequest(ou, $"(sAMAccountName={sam})", SearchScope.Subtree,
                "pwdLastSet", "userAccountControl", "whenCreated", "whenChanged", "uSNChanged", "distinguishedName", "sAMAccountName", "objectGUID");
            var r = (SearchResponse)c.SendRequest(req);
            if (r.Entries.Count == 0) return null;
            var e = r.Entries[0];
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string a in e.Attributes.AttributeNames)
            {
                var v = e.Attributes[a][0];
                d[a] = v is byte[] b ? Convert.ToHexString(b) : v?.ToString() ?? "";
            }
            return d;
        }

        static string Pwd(Dictionary<string, string>? d)
        {
            if (d == null) return "<absent>";
            var raw = long.Parse(d.GetValueOrDefault("pwdLastSet", "0"));
            return raw switch { 0 => "0 (must change)", _ => $"{raw} = {DateTime.FromFileTimeUtc(raw):O}" };
        }
        static string Uac(Dictionary<string, string>? d) => d == null ? "<absent>" : $"{d.GetValueOrDefault("userAccountControl")} (disabled={(int.Parse(d.GetValueOrDefault("userAccountControl", "0")) & 2) != 0})";
        static string Snap(Dictionary<string, string>? d) => d == null ? "<absent>" : $"pwdLastSet={Pwd(d)} uac={Uac(d)} usn={d.GetValueOrDefault("uSNChanged")} whenCreated={d.GetValueOrDefault("whenCreated")} whenChanged={d.GetValueOrDefault("whenChanged")}";

        static string Chain(Error? e)
        {
            var parts = new List<string>();
            for (var x = e; x != null; x = x.InnerError) parts.Add(x.Message);
            return string.Join(" || ", parts);
        }

        var sam = "spk_s2_" + Guid.NewGuid().ToString("N")[..8];
        var dn = $"CN={sam},{ou}";
        Console.WriteLine($"[s2] test account {sam} in {ou}; local UTC {DateTime.UtcNow:O}");

        try
        {
            // Skew between the gateway clock and the DC: whenCreated is written by the DC.
            var t0 = DateTime.UtcNow;
            var created = await provider.CreateMsAdUserAsync(profile, CatalogType.LC, new CreateMsAdUserDto(ou)
            {
                Cn = sam, Name = sam, GivenName = "Spike", Sn = "S2", DisplayName = "Spike S2",
                DistinguishedName = dn, SAMAccountName = sam, UserPrincipalName = sam + "@va.bitai.com",
                ObjectClass = ["top", "person", "organizationalPerson", "user"],
                UserAccountControl = "NORMAL_ACCOUNT,DONT_EXPIRE_PASSWORD", Password = "Spike#Pass1!ab"
            }, CancellationToken.None);
            var t1 = DateTime.UtcNow;
            Console.WriteLine($"[A create] success={created.IsSuccess} err={(created.IsSuccess ? "" : Chain(created.Error))}");
            var a = Read(sam);
            Console.WriteLine($"[A create] {Snap(a)}");
            if (a != null && DateTime.TryParseExact(a["whenCreated"].Split('.')[0], "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var wc))
                Console.WriteLine($"[A create] whenCreated(UTC)={wc:O}; call window {t0:O}..{t1:O}; whenCreated-t0={(wc - t0).TotalSeconds:F1}s (clock skew + 1 s resolution)");

            var dup = await provider.CreateMsAdUserAsync(profile, CatalogType.LC, new CreateMsAdUserDto(ou)
            {
                Cn = sam, Name = sam, DistinguishedName = dn, SAMAccountName = sam, UserPrincipalName = sam + "@va.bitai.com",
                ObjectClass = ["top", "person", "organizationalPerson", "user"], Password = "Spike#Pass1!ab"
            }, CancellationToken.None);
            Console.WriteLine($"[H duplicate create] success={dup.IsSuccess} (expected false: LDAP rejects an existing account)");

            var cur = sam;
            async Task Pass(string label, bool mustChange, string newPwd)
            {
                var sam = cur;
                var before = Read(sam);
                var tA = DateTime.UtcNow;
                var r = await provider.SetMsAdUserPasswordAsync(profile, CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, sam, newPwd, mustChange, CancellationToken.None);
                var tB = DateTime.UtcNow;
                var after = Read(sam);
                var usnDelta = long.Parse(after?.GetValueOrDefault("uSNChanged", "0") ?? "0") - long.Parse(before?.GetValueOrDefault("uSNChanged", "0") ?? "0");
                Console.WriteLine($"[{label}] mustChange={mustChange} success={r.IsSuccess} {(r.IsSuccess ? "" : Chain(r.Error))}");
                Console.WriteLine($"   before: {Snap(before)}");
                Console.WriteLine($"   after : {Snap(after)}");
                Console.WriteLine($"   uSNChanged delta={usnDelta} (more than 1 suggests several writes); window {tA:HH:mm:ss.fff}..{tB:HH:mm:ss.fff}");
            }

            await Pass("B password normal", false, "Spike#Pass2!cd");
            await Task.Delay(1500);
            await Pass("E password again (monotonic?)", false, "Spike#Pass3!ef");
            await Task.Delay(1500);
            await Pass("C password mustChange=true", true, "Spike#Pass4!gh");
            await Pass("D password mustChange=true again (previous already 0)", true, "Spike#Pass5!ij");
            await Pass("B2 password normal after mustChange (0 -> FILETIME)", false, "Spike#Pass6!kl");

            var preDis = Read(sam);
            var dis = await provider.DisableMsAdUserAsync(profile, CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, sam, "spike", CancellationToken.None);
            Console.WriteLine($"[F disable] success={dis.IsSuccess} before={Uac(preDis)} after={Uac(Read(sam))}");
            var dis2 = await provider.DisableMsAdUserAsync(profile, CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, sam, "spike again", CancellationToken.None);
            Console.WriteLine($"[F disable again, already disabled] success={dis2.IsSuccess} after={Uac(Read(sam))} (ambiguity case)");

            var del = await provider.DeleteMsAdUserAsync(profile, CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, sam, CancellationToken.None);
            Console.WriteLine($"[G delete] success={del.IsSuccess} after={(Read(sam) == null ? "absent" : "STILL PRESENT")}");
            var del2 = await provider.DeleteMsAdUserAsync(profile, CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, sam, CancellationToken.None);
            Console.WriteLine($"[G delete again, absent] success={del2.IsSuccess} err={(del2.IsSuccess ? "" : del2.Error?.Message)}");

            // S2b-2: same checks on an account WITHOUT DONT_EXPIRE_PASSWORD (pwdLastSet=0 semantics for must-change).
            var sam2 = "spk_s2_" + Guid.NewGuid().ToString("N")[..8];
            var dn2 = $"CN={sam2},{ou}";
            var c2 = await provider.CreateMsAdUserAsync(profile, CatalogType.LC, new CreateMsAdUserDto(ou)
            {
                Cn = sam2, Name = sam2, GivenName = "Spike", Sn = "S2b", DisplayName = "Spike S2b",
                DistinguishedName = dn2, SAMAccountName = sam2, UserPrincipalName = sam2 + "@va.bitai.com",
                ObjectClass = ["top", "person", "organizationalPerson", "user"],
                UserAccountControl = "NORMAL_ACCOUNT", Password = "Spike#Pass1!ab"
            }, CancellationToken.None);
            Console.WriteLine($"[S2b-2 create without DONT_EXPIRE] success={c2.IsSuccess} {(c2.IsSuccess ? "" : Chain(c2.Error))} {Snap(Read(sam2))}");
            cur = sam2;
            await Pass("S2b-2 mustChange=true (account can expire)", true, "Spike#Pass7!mn");
            await Pass("S2b-2 mustChange=true again (previous already 0)", true, "Spike#Pass8!op");
            await Pass("S2b-2 normal after must-change", false, "Spike#Pass9!qr");
            var d2 = await provider.DeleteMsAdUserAsync(profile, CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, sam2, CancellationToken.None);
            Console.WriteLine($"[S2b-2 delete] success={d2.IsSuccess}");
        }
        finally
        {
            if (Read(sam) != null)
            {
                using var c = Raw();
                c.SendRequest(new DeleteRequest(dn));
                Console.WriteLine("[cleanup] test account removed");
            }
        }
    }

    public static async Task RunRawMustChangeAsync(IConfiguration config)
    {
        var host = config["Ad:Host"]!; var upn = config["Ad:User"]!; var pwd = config["Ad:Password"]!; var ou = config["Ad:TestOu"]!;
        var profile = new LdapServerProfileOption { ProfileId = "BITAIVA", Server = host, DefaultDomainName = "BITAIVA", BindAccountName = config["Ad:BindAccountName"] ?? upn, BindAccountPassword = pwd, ConnectionTimeout = 10, UseSSL = true, Port = "Default", BaseDN = config["Ad:BaseDn"]!, PortForGlobalCatalog = "Default", BaseDNforGlobalCatalog = "DC=bitai,DC=com" };
        var provider = new BitaiLdapHelperProvider(NullLogger<BitaiLdapHelperProvider>.Instance, new NovellLdapConnectionFactoryAdapter());
        LdapConnection Raw() { var c = new LdapConnection(new LdapDirectoryIdentifier(host, 636)); c.SessionOptions.SecureSocketLayer = true; c.SessionOptions.VerifyServerCertificate = (_, _) => true; c.SessionOptions.ProtocolVersion = 3; c.AuthType = AuthType.Basic; c.Credential = new NetworkCredential(upn, pwd); c.Bind(); return c; }
        string Get(string sam, string attr) { using var c = Raw(); var r = (SearchResponse)c.SendRequest(new SearchRequest(ou, $"(sAMAccountName={sam})", SearchScope.Subtree, attr)); return r.Entries.Count == 0 ? "<absent>" : r.Entries[0].Attributes[attr]?[0]?.ToString() ?? "<null>"; }
        var sam = "spk_s2_" + Guid.NewGuid().ToString("N")[..8]; var dn = $"CN={sam},{ou}";
        var cr = await provider.CreateMsAdUserAsync(profile, CatalogType.LC, new CreateMsAdUserDto(ou) { Cn = sam, Name = sam, GivenName = "Spike", Sn = "Raw", DisplayName = "Spike Raw", DistinguishedName = dn, SAMAccountName = sam, UserPrincipalName = sam + "@va.bitai.com", ObjectClass = ["top", "person", "organizationalPerson", "user"], UserAccountControl = "NORMAL_ACCOUNT", Password = "Spike#Pass1!ab" }, CancellationToken.None);
        Console.WriteLine($"[raw] create success={cr.IsSuccess}");
        try
        {
            Console.WriteLine($"[raw] created pwdLastSet={Get(sam, "pwdLastSet")} usn={Get(sam, "uSNChanged")}");
            using (var c = Raw())
            {
                var m = new ModifyRequest(dn, DirectoryAttributeOperation.Replace, "pwdLastSet", "0");
                try { c.SendRequest(m); Console.WriteLine("[raw] replace pwdLastSet=0 accepted"); } catch (DirectoryOperationException e) { Console.WriteLine("[raw] replace pwdLastSet=0 REJECTED: " + e.Message); }
            }
            Console.WriteLine($"[raw] after raw pwdLastSet=0 -> pwdLastSet={Get(sam, "pwdLastSet")} usn={Get(sam, "uSNChanged")}");
            var r = await provider.SetMsAdUserPasswordAsync(profile, CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, sam, "Spike#Pass7!mn", true, CancellationToken.None);
            Console.WriteLine($"[raw] provider SetPassword(mustChange=true) success={r.IsSuccess} -> pwdLastSet={Get(sam, "pwdLastSet")} usn={Get(sam, "uSNChanged")}");
            using (var c = Raw()) { try { c.SendRequest(new ModifyRequest(dn, DirectoryAttributeOperation.Replace, "pwdLastSet", "0")); } catch (Exception e) { Console.WriteLine("[raw] second replace failed: " + e.Message); } }
            Console.WriteLine($"[raw] after raw pwdLastSet=0 again -> pwdLastSet={Get(sam, "pwdLastSet")}");
        }
        finally { using var c = Raw(); c.SendRequest(new DeleteRequest(dn)); Console.WriteLine("[raw] cleanup done"); }
    }
}
