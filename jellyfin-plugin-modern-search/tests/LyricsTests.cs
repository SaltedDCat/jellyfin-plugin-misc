using System.Reflection;
using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ModernSearch;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

internal static class LyricsTests
{
    public static void Run(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("modern-search-lyrics-");
        try
        {
            var user = new User("listener", "auth", "reset") { Id = Guid.NewGuid() };
            var song = new Song { Id = Guid.NewGuid(), Path = Path.Combine(folder.FullName, "song.flac") };
            var users = Stub.Create<IUserManager>((method, args) =>
                method.Name == nameof(IUserManager.GetUserById) && args is [Guid id] && id == user.Id ? user : null);
            var library = Stub.Create<ILibraryManager>((method, args) =>
                method.Name == nameof(ILibraryManager.GetItemById) && method.GetGenericArguments() is [var type]
                && type == typeof(Audio) && args is [Guid id, User listener] && listener == user && id == song.Id
                    ? song : null);
            var context = new DefaultHttpContext();
            var controller = new ModernSearchController(null!, null!, library, users)
            {
                ControllerContext = new ControllerContext { HttpContext = context }
            };
            void SignIn(Guid id) => context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("Jellyfin-UserId", id.ToString())], "test"));

            check(controller.Lyrics(song.Id) is ForbidResult, "missing user claim");
            SignIn(Guid.NewGuid());
            check(controller.Lyrics(song.Id) is ForbidResult, "unknown user");
            SignIn(user.Id);
            check(controller.Lyrics(Guid.NewGuid()) is NotFoundResult, "song outside user library");

            var sidecar = Path.ChangeExtension(song.Path, ".lrc");
            var source = Path.Combine(folder.FullName, "歌词.LRC");
            var text = Path.ChangeExtension(song.Path, ".txt");
            File.WriteAllText(text, "plain lyrics");
            song.Streams.Add(new() { Type = MediaStreamType.Lyric, Path = text });
            song.Streams.Add(new() { Type = MediaStreamType.Lyric, Path = source });
            check(controller.Lyrics(song.Id) is NotFoundResult, "missing LRC and unrelated TXT");

            void CheckDownload(string path)
            {
                var result = (FileStreamResult)controller.Lyrics(song.Id);
                using var stream = result.FileStream;
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                check(result.FileDownloadName == Path.GetFileName(path) && result.ContentType == "text/plain",
                    "LRC filename and content type");
                check(bytes.ToArray().SequenceEqual(File.ReadAllBytes(path)), "original LRC bytes");
            }

            File.WriteAllBytes(sidecar, [0xff, 0xfe, 0x41, 0x00]);
            CheckDownload(sidecar);
            File.WriteAllBytes(source, "\uFEFF[ar:原唱]\r\n[00:01.23][00:03.45]歌词\r\n"u8.ToArray());
            CheckDownload(source);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class Song : Audio
    {
        public List<MediaStream> Streams { get; } = [];
        public override IReadOnlyList<MediaStream> GetMediaStreams() => Streams;
    }

    private class Stub : DispatchProxy
    {
        private Func<MethodInfo, object?[], object?> _invoke = null!;

        public static T Create<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
        {
            var proxy = Create<T, Stub>();
            ((Stub)(object)proxy)._invoke = invoke;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _invoke(method!, args!);
    }
}
