using System.Security.AccessControl;
using System.Security.Principal;
using HermesOvms.Installer;

namespace HermesOvms.Configuration;

public enum LaunchBlocker { StaleGeneration, UnprotectedLocation, InvalidDeployment, IndependentAuthorityRequired }

public static class ProtectedLocation
{
    internal static bool ReadOnlyForOrdinaryUsers(RawSecurityDescriptor security,bool strictAncestor=false,bool ownedBoundary=false)
    {
        static bool Trusted(SecurityIdentifier? sid)=>sid!=null && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.Value=="S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        if(!Trusted(security.Owner) || security.DiscretionaryAcl==null)return false;
        if(ownedBoundary && !security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected))return false;
        var permitted=(int)(FileSystemRights.ReadAndExecute|FileSystemRights.Synchronize);
        if(strictAncestor)permitted|=(int)(FileSystemRights.CreateFiles|FileSystemRights.CreateDirectories);
        foreach(GenericAce entry in security.DiscretionaryAcl)
        {
            if(entry is not CommonAce ace || ace.IsCallback)return false;
            if(strictAncestor && (ace.AceFlags & AceFlags.InheritOnly)!=0)continue;
            if(ace.AceQualifier==AceQualifier.AccessDenied)continue;
            if(ace.AceQualifier!=AceQualifier.AccessAllowed || !Trusted(ace.SecurityIdentifier) && (ace.AccessMask & ~permitted)!=0)return false;
        }
        return true;
    }

    internal static void RequireProtected(string path,bool directory,bool strictAncestor=false,bool ownedBoundary=false)
    {
        FileSystemSecurity acl=directory?new DirectoryInfo(path).GetAccessControl():new FileInfo(path).GetAccessControl();
        if(!ReadOnlyForOrdinaryUsers(new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(),0),strictAncestor,ownedBoundary))throw new UnauthorizedAccessException();
    }

    public static LaunchBlocker Inspect(string parent,DeploymentEnrollment ticket,DeploymentReceipt receipt,GenerationState expected,GenerationState observed)
    {
        if(expected!=observed || expected is not {Epoch:>0,Content.Sequence:>0} || !Enum.IsDefined(expected.Content.View) ||
            expected.Content.LockSha256 is not {Length:64} digest || !digest.All(Uri.IsHexDigit) || expected.LedgerSha256!=receipt.ManifestSha256)return LaunchBlocker.StaleGeneration;
        try
        {
            using var lease=DeploymentTree.HoldForInspection(parent,ticket,digest+":"+expected.Content.View,receipt,(path,directory)=>{
                var inside=path.Equals(parent,StringComparison.OrdinalIgnoreCase) || path.StartsWith(parent+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
                if(directory && inside && ProfileTransaction.MayAddFile(path))throw new UnauthorizedAccessException();
                RequireProtected(path,directory,!inside,path.Equals(parent,StringComparison.OrdinalIgnoreCase));
            },requireServingLayout:true);
            return LaunchBlocker.IndependentAuthorityRequired;
        }
        catch(UnauthorizedAccessException){return LaunchBlocker.UnprotectedLocation;}
        catch(Exception failure) when(failure is IOException or InvalidDataException or System.Text.Json.JsonException or System.Security.SecurityException){return LaunchBlocker.InvalidDeployment;}
    }
}