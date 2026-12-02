using Android.Content;
using Android.Provider;

namespace HerdrRemote.Services;

// Android 10+ can add app-created images without storage permission.
public static partial class PhotoLibrary
{
	public static partial async Task SaveAsync(byte[] png, string name)
	{
		ContentValues values = new();
		values.Put(MediaStore.IMediaColumns.DisplayName, name);
		values.Put(MediaStore.IMediaColumns.MimeType, "image/png");
		if (OperatingSystem.IsAndroidVersionAtLeast(29)) { values.Put(MediaStore.IMediaColumns.RelativePath, $"{Android.OS.Environment.DirectoryPictures}/Remote Shell"); } // Android 10 added relative paths.
		else
		{
			if (await Permissions.RequestAsync<Permissions.StorageWrite>() != PermissionStatus.Granted) { throw new IOException("No permission to save photos."); }
			// Without a path, the legacy provider names every image .jpg.
			string pictures = Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryPictures)?.AbsolutePath ?? throw new IOException("The Pictures directory could not be found.");
			string album = Directory.CreateDirectory(Path.Combine(pictures, "Remote Shell")).FullName;
			values.Put(MediaStore.IMediaColumns.Data, Path.Combine(album, $"{Path.GetFileNameWithoutExtension(name)}-{Guid.NewGuid():N}.png"));
		}
		ContentResolver resolver = Platform.AppContext.ContentResolver ?? throw new IOException("No content resolver.");
		Android.Net.Uri uri = resolver.Insert(MediaStore.Images.Media.ExternalContentUri!, values) ?? throw new IOException("The photo could not be created.");
		await using Stream output = resolver.OpenOutputStream(uri) ?? throw new IOException("The photo could not be opened.");
		await output.WriteAsync(png);
	}
}
