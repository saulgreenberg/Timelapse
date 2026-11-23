using System;
using System.IO;
using System.Windows.Media.Imaging;
using Timelapse.ControlsDataEntry;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.Enums;
using Timelapse.Standards;

namespace Timelapse.ImageSetLoadingPipeline
{
    /// <summary>
    /// Encapsulates the logic necessary to load an image from disk into the system.
    /// </summary>
    public class ImageLoader(string relativePath, FileInfo fileInfo, DataEntryHandler dataHandler)
    {
        #region Public Properties
        public string RootPathToImages => dataHandler.FileDatabase.RootPathToImages;

        public bool RequiresDatabaseInsert
        {
            get;
            private set;
        }

        public ImageRow File
        {
            get;
            private set;
        }

        // The preview shown in the busy indicator while loading.
        // Persistent (rather than Ephemeral) reads and decodes the image now, on the calling background thread.
        // Ephemeral would defer that to when the preview is drawn on the UI thread, which on slow drives froze the window for seconds at a time.
        public BitmapSource BitmapSource
        {
            get
            {
                field ??= File.LoadBitmap(RootPathToImages,
                    Constant.ImageValues.PreviewWidth128,
                    ImageDisplayIntentEnum.Persistent,
                    ImageDimensionEnum.UseWidth,
                    out _);

                return field;
            }
            // ReSharper disable once UnusedMember.Local
            private set;
        }

        #endregion

        #region CreateFileRow and LoadImage
        // Loading an image is done in two steps:
        // - CreateFileRow creates the file's row. It doesn't access the disk, so it is quick, but as it uses the file table it is not thread safe,
        //   so it is called on one thread for all the files.
        // - LoadImage reads the file's times and metadata from disk. It is the slow step (especially on slow drives), so it can be called
        //   in parallel for many files, and skipped for files not yet read when loading is cancelled.
        public void CreateFileRow()
        {
            // Set the loader's file member.
            RequiresDatabaseInsert = true;

            // Skip the per-file call to the database
            File = dataHandler.FileDatabase.FileTable.NewRow(fileInfo);
            File.RelativePath = relativePath;
        }

        public void LoadImage()
        {
            // Set the date from the file's creation or last write time, as a default for when the metadata has no date
            File.SetDateTimeFromFileInfo(this.RootPathToImages);

            // Try to set the metadata fields specified in ImageMetadataOnLoad, as well as the date from either the metadata or the file time depending on what is available
            if (GlobalReferences.TimelapseState.MetadataOnLoad != null && GlobalReferences.TimelapseState.MetadataOnLoad.SelectedImageMetadataDataLabels != null &&
                GlobalReferences.TimelapseState.MetadataOnLoad.SelectedImageMetadataDataLabels.Count > 0)
            {
                File.TryReadMetadataAndSetMetadataFields(this.RootPathToImages, GlobalReferences.TimelapseState.MetadataOnLoad);
            }

            // Try to update the datetime (which is currently recorded as the file's date) with the metadata date time the image was taken instead
            // Note that videos do not have these metadata fields
            // Strategy is to set date from either the metadata or the file time depending on what is available
            File.TryReadDateTimeOriginalFromMetadata(this.RootPathToImages);

            // CamtrapDP standard: Whenever a new image is loaded, we assign:
            // - a GUID to its mediaID
            // - a GUID to its observationID.
            // - a file type to its FileMediaType (e.g., image/jpeg, video/mp4, etc)
            // Doing it here means that duplicates, if created, will have the same mediaID
            // When creating the duplicate, we will change the observationID to a different GUID.
            if (dataHandler.FileDatabase.MetadataTablesIsCamtrapDPStandard())
            {
               File.SetValueFromDatabaseString(CamtrapDPConstants.Media.MediaID, Guid.NewGuid().ToString());
               File.SetValueFromDatabaseString(CamtrapDPConstants.Observations.ObservationID, Guid.NewGuid().ToString());
               File.SetValueFromDatabaseString(CamtrapDPConstants.Media.FileMediatype, HelperGetFileMediaType(File.File));
            }
        }

        private static string HelperGetFileMediaType(string fileName)
        {
            string extension = System.IO.Path.GetExtension(fileName);
            string fileMediaType;
            if (string.Equals(extension, Constant.File.JpgFileExtension, StringComparison.OrdinalIgnoreCase) ||
               (string.Equals(extension, Constant.File.JpegFileExtension, StringComparison.OrdinalIgnoreCase)))
            {
                fileMediaType = "image/jpeg";
            }
            else
            {
                fileMediaType = "video";
                switch (extension.ToLower())
                {
                    case Constant.File.ASFFileExtension:
                        fileMediaType += $"/{Constant.File.ASFFileExtension.TrimStart('.')}";
                        break;
                    case Constant.File.AviFileExtension:
                        fileMediaType += $"/{Constant.File.AviFileExtension.TrimStart('.')}";
                        break;
                    case Constant.File.Mp4FileExtension:
                        fileMediaType += $"/{Constant.File.Mp4FileExtension.TrimStart('.')}";
                        break;
                    case Constant.File.MovFileExtension:
                        fileMediaType += $"/{Constant.File.MovFileExtension.TrimStart('.')}";
                        break;
                }
            }
            return fileMediaType;
        }
        #endregion
    }
}
