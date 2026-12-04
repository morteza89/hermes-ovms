namespace HermesOvms.Installer;

public enum GenerationChange { Install, Update, Rollback }

// Request data only. The installation authority must independently reconstruct and validate it.
public sealed record GenerationContent(long Sequence,string LockSha256,ModelView View);
public sealed record GenerationState(long Epoch,GenerationContent Content,string LedgerSha256);
public sealed record GenerationRequest(int Schema,GenerationChange Change,GenerationState? Expected,
    long NextEpoch,GenerationContent Destination,GenerationState? Retained);

public static class ProtectedDeployment
{
    public static bool MatchesCurrentRequest(ReleaseAuthority authority,ApprovedTarget runtime,GenerationRequest request,
        GenerationState? independentlyObserved,GenerationState? independentlyRetained=null)=>
        request==Prepare(authority,runtime,request.Destination.View,request.Change,independentlyObserved,independentlyRetained);

    public static GenerationRequest Prepare(ReleaseAuthority authority,ApprovedTarget runtime,ModelView view,
        GenerationChange change,GenerationState? current,GenerationState? retained=null)
    {
        using var guard=new ReleaseGuard(authority.Root);
        authority.RequireCurrent(runtime,guard.Directory.Root);
        if(runtime.Provisioning?.RuntimeId!=runtime.Artifact.Id || !Enum.IsDefined(view))throw ReleaseAuthority.Invalid();
        var destination=new GenerationContent(runtime.Sequence,runtime.LockDigest,view);
        static bool Valid(GenerationState state)=>state.Epoch>0 && state.Content is {Sequence:>0} content &&
            Enum.IsDefined(content.View) && ReleaseAuthority.Hash(content.LockSha256) && ReleaseAuthority.Hash(state.LedgerSha256);
        if(current!=null && (!Valid(current) || current.Content.Sequence>destination.Sequence ||
            current.Content.Sequence==destination.Sequence && current.Content.LockSha256!=destination.LockSha256))throw ReleaseAuthority.Invalid();
        var allowed=change switch
        {
            GenerationChange.Install=>current==null && retained==null,
            GenerationChange.Update=>current!=null && current.Content!=destination && retained==null,
            GenerationChange.Rollback=>current!=null && retained!=null && Valid(retained) && retained.Epoch<current.Epoch &&
                retained.Content==destination && current.Content!=destination,
            _=>false
        };
        if(!allowed)throw ReleaseAuthority.Invalid();
        return new(1,change,current,checked((current?.Epoch??0)+1),destination,retained);
    }
}