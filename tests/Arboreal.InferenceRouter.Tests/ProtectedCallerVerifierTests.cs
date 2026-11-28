using System.Security.Cryptography;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Http;

namespace Arboreal.InferenceRouter.Tests;

public sealed class ProtectedCallerVerifierTests
{
    [Fact]
    public async Task ProtectedCallerVerifierUsesOnlyOneEnrolledOpaqueProof()
    {
        var enrolled = Enrollment();
        var verify = new ProtectedCallerVerifier([enrolled]);
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Inference-Policy-Group"] = enrolled.Group;
        context.Request.Headers["X-Air-Owner"] = enrolled.Owner;
        Assert.Null(await verify.VerifyAsync(context, CancellationToken.None));
        context.Request.Headers.Authorization = "Bearer " + new string('b', 43);
        Assert.Null(await verify.VerifyAsync(context, CancellationToken.None));
        var proof = "Bearer " + new string('a', 43);
        context.Request.Headers.Authorization = new Microsoft.Extensions.Primitives.StringValues([proof, proof]);
        Assert.Null(await verify.VerifyAsync(context, CancellationToken.None));
        context.Request.Headers.Authorization = proof;
        context.Request.Headers["X-Inference-Policy-Group"] = Guid.NewGuid().ToString("N");
        var scope = Assert.IsType<VerifiedInferenceScope>(await verify.VerifyAsync(context, CancellationToken.None));
        Assert.Equal(enrolled.Owner, scope.Owner);
        Assert.Equal(enrolled.Group, scope.ExistingGroup);
        Assert.Equal(enrolled.Permissions, scope.Permissions);
        Assert.Equal(enrolled.Allow, scope.Allow);
    }

    [Fact]
    public void ProtectedCallerVerifierRefusesDuplicateProofsAndOutOfScopePermissions()
    {
        var enrolled = Enrollment();
        Assert.Throws<RouterConfigException>(() => new ProtectedCallerVerifier([enrolled, enrolled with { Owner = "other" }]));
        Assert.Throws<RouterConfigException>(() => new ProtectedCallerVerifier([enrolled with { Permissions = OwnedInferencePermission.Administer }]));
    }

    private static ProtectedCallerEnrollment Enrollment() => new(Convert.ToHexString(SHA256.HashData(
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"u8)), "caller", Guid.NewGuid().ToString("N"),
        OwnedInferencePermission.Inference | OwnedInferencePermission.Read, ["private"], []);
}
