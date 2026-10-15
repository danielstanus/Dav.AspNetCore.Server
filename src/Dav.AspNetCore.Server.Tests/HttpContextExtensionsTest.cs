using Dav.AspNetCore.Server.Http.Headers;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Dav.AspNetCore.Server.Tests;

public class HttpContextExtensionsTest
{
    [Fact]
    public void GetTypedWebDavHeaders_AbsoluteIfTagWithPathBase_MapsToStoreUri()
    {
        // arrange
        var context = new DefaultHttpContext();
        context.Request.PathBase = new PathString("/dav");
        context.Request.Headers["If"] =
            "<http://localhost/dav/dir> (<urn:uuid:11111111-1111-1111-1111-111111111111>)";

        // act
        var headers = context.Request.GetTypedWebDavHeaders();

        // assert
        var condition = Assert.Single(headers.If);
        Assert.Equal("/dir", condition.Uri!.LocalPath);
        Assert.Equal("urn:uuid:11111111-1111-1111-1111-111111111111", condition.Tokens[0].Value);
    }

    [Fact]
    public void GetTypedWebDavHeaders_UntaggedIfCondition_KeepsNullUri()
    {
        // arrange
        var context = new DefaultHttpContext();
        context.Request.PathBase = new PathString("/dav");
        context.Request.Headers["If"] = "(<urn:uuid:11111111-1111-1111-1111-111111111111>)";

        // act
        var headers = context.Request.GetTypedWebDavHeaders();

        // assert
        var condition = Assert.Single(headers.If);
        Assert.Null(condition.Uri);
    }

    [Fact]
    public void GetTypedWebDavHeaders_ForeignIfTag_IsKeptUntouched()
    {
        // arrange
        var context = new DefaultHttpContext();
        context.Request.PathBase = new PathString("/dav");
        context.Request.Headers["If"] =
            "<http://other-host/x> (<urn:uuid:11111111-1111-1111-1111-111111111111>)";

        // act
        var headers = context.Request.GetTypedWebDavHeaders();

        // assert
        var condition = Assert.Single(headers.If);
        Assert.Equal("http://other-host/x", condition.Uri!.AbsoluteUri);
    }

    [Fact]
    public void GetTypedWebDavHeaders_EmptyPathBase_KeepsTagsUntouched()
    {
        // arrange
        var context = new DefaultHttpContext();
        context.Request.Headers["If"] =
            "<http://localhost/dav/dir> (<urn:uuid:11111111-1111-1111-1111-111111111111>)";

        // act
        var headers = context.Request.GetTypedWebDavHeaders();

        // assert
        var condition = Assert.Single(headers.If);
        Assert.Equal("http://localhost/dav/dir", condition.Uri!.AbsoluteUri);
    }
}
