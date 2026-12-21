using System.Security.Cryptography; using System.Text; using LLATIA.Core.Identity;
var path=Path.Combine(AppContext.BaseDirectory,"probe.bin"); var entropy=Encoding.UTF8.GetBytes("LLATIA Mac persistence probe");
if(args.Length>0 && args[0]=="save") { var cipher=PlatformProtectedData.Protect(Encoding.UTF8.GetBytes("synthetic-test-token"),entropy,DataProtectionScope.CurrentUser); File.WriteAllBytes(path,cipher); Console.WriteLine("Saved protected test credential."); return; }
var bytes=File.ReadAllBytes(path); if(Encoding.UTF8.GetString(PlatformProtectedData.Unprotect(bytes,entropy,DataProtectionScope.CurrentUser))!="synthetic-test-token")throw new Exception("Persistence mismatch");
try { PlatformProtectedData.Unprotect(bytes,new byte[]{1},DataProtectionScope.CurrentUser);throw new Exception("Entropy boundary failed"); } catch(AuthenticationTagMismatchException) { }
bytes[^1]^=1; try { PlatformProtectedData.Unprotect(bytes,entropy,DataProtectionScope.CurrentUser); throw new Exception("Tamper boundary failed"); } catch(AuthenticationTagMismatchException) { }
Console.WriteLine("Cross-process restore, entropy isolation and tamper rejection passed.");
