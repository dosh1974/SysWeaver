/////////////////////////////////////////////////////////////////////////////////
//
// Photoshop PSD FileType Plugin for Paint.NET
// http://psdplugin.codeplex.com/
//
// This software is provided under the MIT License:
//   Copyright (c) 2006-2007 Frank Blumenberg
//   Copyright (c) 2010-2017 Tao Yue
//
// Portions of this file are provided under the BSD 3-clause License:
//   Copyright (c) 2006, Jonas Beckeman
//
// See LICENSE.txt for complete licensing and attribution information.
//
/////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;

using PhotoshopFile.Compression;

namespace PhotoshopFile
{
  public class ChannelList : List<Channel>
  {
    /// <summary>
    /// Returns channels with nonnegative IDs as an array, so that accessing
    /// a channel by Id can be optimized into pointer arithmetic rather than
    /// being implemented as a List scan.
    /// </summary>
    /// <remarks>
    /// This optimization is crucial for blitting lots of pixels back and
    /// forth between Photoshop's per-channel representation, and Paint.NET's
    /// per-pixel BGRA representation.
    /// </remarks>
    public Channel[] ToIdArray()
    {
      var maxId = this.Max(x => x.ID);
      var idArray = new Channel[maxId + 1];
      foreach (var channel in this)
      {
        if (channel.ID >= 0)
          idArray[channel.ID] = channel;
      }
      return idArray;
    }

    public ChannelList()
      : base()
    {
    }

    public Channel GetId(int id)
    {
      return this.Single(x => x.ID == id);
    }

    public bool ContainsId(int id)
    {
      return this.Exists(x => x.ID == id);
    }
  }

  ///////////////////////////////////////////////////////////////////////////

  [DebuggerDisplay("ID = {ID}")]
  public class Channel
  {
    /// <summary>
    /// The layer to which this channel belongs
    /// </summary>
    public Layer Layer { get; private set; }

    /// <summary>
    /// Channel ID.
    /// <list type="bullet">
    /// <item>-1 = transparency mask</item>
    /// <item>-2 = user-supplied layer mask, or vector mask</item>
    /// <item>-3 = user-supplied layer mask, if channel -2 contains a vector mask</item>
    /// <item>
    /// Nonnegative channel IDs give the actual image channels, in the
    /// order defined by the colormode.  For example, 0, 1, 2 = R, G, B.
    /// </item>
    /// </list>
    /// </summary>
    public short ID { get; set; }

    public Rectangle Rect
    {
      get
      {
        switch (ID)
        {
          case -2:
            return Layer.Masks.LayerMask.Rect;
          case -3:
            return Layer.Masks.UserMask.Rect;
          default:
            return Layer.Rect;
        }
      }
    }

    /// <summary>
    /// Total length of the channel data, including compression headers.
    /// 0 means no data at all (not even the compression word), see <see cref="CompressImageData"/>.
    /// </summary>
    public long Length { get; set; }

    /// <summary>
    /// Raw image data for this color channel, in compressed on-disk format.
    /// </summary>
    /// <remarks>
    /// If null, the ImageData will be automatically compressed during save.
    /// </remarks>
    public byte[] ImageDataRaw
    {
      get
      {
        // Pooled data (see LoadContext.PoolCompositeImageData) is copied to an array on first use
        if ((imageDataRaw == null) && !pooledImageDataRaw.IsEmpty)
        {
          imageDataRaw = pooledImageDataRaw.ToArray();
          pooledImageDataRaw = default;
        }
        return imageDataRaw;
      }
      set
      {
        imageDataRaw = value;
        pooledImageDataRaw = default;
      }
    }

    byte[] imageDataRaw;
    ReadOnlyMemory<byte> pooledImageDataRaw;

    /// <summary>
    /// The raw image data (see <see cref="ImageDataRaw"/>) without copying pooled data (see <see cref="LoadContext.PoolCompositeImageData"/>),
    /// pooled data is only valid until the <see cref="PsdFile"/> is disposed.
    /// Empty if there is no raw data.
    /// </summary>
    public ReadOnlyMemory<byte> ImageDataRawMemory => imageDataRaw ?? pooledImageDataRaw;

    /// <summary>
    /// Set the raw data to a part of a pooled buffer (owned by the <see cref="PsdFile"/>), or clear it (default).
    /// </summary>
    internal void SetPooledImageDataRaw(ReadOnlyMemory<byte> data)
    {
      imageDataRaw = null;
      pooledImageDataRaw = data;
    }

    /// <summary>
    /// True if the raw data is a part of a pooled buffer.
    /// </summary>
    internal bool HasPooledImageDataRaw => (imageDataRaw == null) && !pooledImageDataRaw.IsEmpty;

    /// <summary>
    /// Decompressed image data for this color channel.
    /// </summary>
    /// <remarks>
    /// When making changes to the ImageData, set ImageDataRaw to null so that
    /// the correct data will be compressed during save.
    /// </remarks>
    public byte[] ImageData { get; set; }

    /// <summary>
    /// Image compression method used.
    /// </summary>
    public ImageCompression ImageCompression { get; set; }

    /// <summary>
    /// RLE-compressed length of each row.
    /// </summary>
    public RleRowLengths RleRowLengths { get; set; }

    //////////////////////////////////////////////////////////////////

    internal Channel(short id, Layer layer)
    {
      ID = id;
      Layer = layer;
    }

    internal Channel(PsdBinaryReader reader, Layer layer)
    {
      Util.DebugMessage(reader.BaseStream, "Load, Begin, Channel");
        
      ID = reader.ReadInt16();
      Length = (layer.PsdFile.IsLargeDocument)
        ? reader.ReadInt64()
        : reader.ReadInt32();
      Layer = layer;

      Util.DebugMessage(reader.BaseStream, $"Load, End, Channel, {ID}");
    }

    internal void Save(PsdBinaryWriter writer)
    {
      Util.DebugMessage(writer.BaseStream, "Save, Begin, Channel");

      writer.Write(ID);
      if (Layer.PsdFile.IsLargeDocument)
      {
        writer.Write(Length);
      }
      else
      {
        writer.Write((Int32)Length);
      }

      Util.DebugMessage(writer.BaseStream, $"Save, End, Channel, {ID}");
    }

    //////////////////////////////////////////////////////////////////

    internal void LoadPixelData(PsdBinaryReader reader)
    {
      Util.DebugMessage(reader.BaseStream, "Load, Begin, Channel image");

      if (Length == 0)
      {
        ImageCompression = ImageCompression.Raw;
        ImageDataRaw = new byte[0];
        return;
      }

      var endPosition = reader.BaseStream.Position + this.Length;
      ImageCompression = (ImageCompression)reader.ReadInt16();
      var longDataLength = this.Length - 2;
      Util.CheckByteArrayLength(longDataLength);
      var dataLength = (int)longDataLength;

      switch (ImageCompression)
      {
        case ImageCompression.Raw:
          ImageDataRaw = reader.ReadBytes(dataLength);
          break;
        case ImageCompression.Rle:
          // RLE row lengths
          RleRowLengths = new RleRowLengths(reader, Rect.Height,
            Layer.PsdFile.IsLargeDocument);
          var rleDataLength = (int)(endPosition - reader.BaseStream.Position);
          if (rleDataLength < 0)
            throw new PsdInvalidException("The RLE row lengths of channel " + ID + " are longer than the channel data.");
          // The row lengths should sum to rleDataLength, the decoder does not use them (rows are decoded sequentially), so a mismatch is tolerated.

          // The PSD specification states that rows are padded to even sizes.
          // However, Photoshop doesn't actually do this.  RLE rows can have
          // odd lengths in the header, and there is no padding between rows.
          ImageDataRaw = reader.ReadBytes(rleDataLength);
          break;
        case ImageCompression.Zip:
        case ImageCompression.ZipPrediction:
          ImageDataRaw = reader.ReadBytes(dataLength);
          break;

        default:
          throw new PsdInvalidException("Unknown image compression method " + (int)ImageCompression + " in channel " + ID + ".");
      }

      Util.DebugMessage(reader.BaseStream, $"Load, End, Channel image, {ID}");
    }

    /// <summary>
    /// Decodes the raw image data from the compressed on-disk format into
    /// an uncompressed bitmap, in native byte order.
    /// For raw 1 and 8 bit data, <see cref="ImageData"/> is set to the same array as <see cref="ImageDataRaw"/> (no copy).
    /// </summary>
    /// <exception cref="PsdInvalidException">The compression method is unknown, or ZIP with prediction is used with a bit depth other than 16 or 32,
    /// or the channel rect has a negative size or is more than 5 times wider or higher than the document (<see cref="Util.CheckLayerSize"/>, checked before allocating).</exception>
    /// <exception cref="RleException">The RLE data is corrupt.</exception>
    /// <exception cref="System.IO.EndOfStreamException">The RLE data is truncated.</exception>
    /// <exception cref="System.IO.InvalidDataException">The ZIP data is corrupt or truncated.</exception>
    public void DecodeImageData()
    {
      if (ImageDataRaw == null)
        throw new InvalidOperationException("Channel " + ID + " has no image data" + (Layer.PsdFile.IsDisposed ? ", the file was disposed." : Layer.PsdFile.HasLayerImageData ? "." : ", the file was loaded without the layer image data (LoadContext.LoadLayerImageData)."));
      Util.CheckLayerSize(Rect.Size, Layer.PsdFile);
      if ((ImageCompression == ImageCompression.Raw)
        && (Layer.PsdFile.BitDepth <= 8))
      {
        ImageData = ImageDataRaw;
        return;
      }

      var image = ImageDataFactory.Create(this, ImageDataRaw);
      var longLength = (long)image.BytesPerRow * Rect.Height;
      Util.CheckByteArrayLength(longLength);
      ImageData = new byte[longLength];
      image.Read(ImageData);
    }

    /// <summary>
    /// Compresses the image data (with <see cref="ImageCompression"/>) into <see cref="ImageDataRaw"/> and sets <see cref="Length"/>.
    /// Nothing is done if <see cref="ImageDataRaw"/> is already set.
    /// A channel without any data (<see cref="ImageData"/> and <see cref="ImageDataRaw"/> null) gets a <see cref="Length"/> of 0, it is saved without any data
    /// (not even the compression word) and loaded back as an empty raw channel.
    /// </summary>
    public void CompressImageData()
    {
      // Do not recompress if compressed data is already present.
      if (ImageDataRaw != null)
        return;

      if (ImageData == null)
      {
        Length = 0;
        return;
      }

      if (ImageCompression == ImageCompression.Rle)
      {
        RleRowLengths = new RleRowLengths(Rect.Height);
      }

      var compressor = ImageDataFactory.Create(this, null);
      compressor.Write(ImageData);
      ImageDataRaw = compressor.ReadCompressed();

      Length = 2 + ImageDataRaw.Length;
      if (ImageCompression == ImageCompression.Rle)
      {
        var rowLengthSize = Layer.PsdFile.IsLargeDocument ? 4 : 2;
        Length += rowLengthSize * Rect.Height;
      }
    }

    internal void SavePixelData(PsdBinaryWriter writer)
    {
      Util.DebugMessage(writer.BaseStream, "Save, Begin, Channel image");

      // A channel length of 0 means no data at all (LoadPixelData reads nothing either)
      if ((Length == 0) || (ImageDataRaw == null))
      {
        return;
      }

      writer.Write((short)ImageCompression);

      if (ImageCompression == PhotoshopFile.ImageCompression.Rle)
      {
        RleRowLengths.Write(writer, Layer.PsdFile.IsLargeDocument);
      }
      writer.Write(ImageDataRaw);

      Util.DebugMessage(writer.BaseStream, $"Save, End, Channel image, {ID}");
    }

  }
}