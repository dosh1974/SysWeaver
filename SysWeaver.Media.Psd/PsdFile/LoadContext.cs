/////////////////////////////////////////////////////////////////////////////////
//
// Photoshop PSD FileType Plugin for Paint.NET
// http://psdplugin.codeplex.com/
//
// This software is provided under the MIT License:
//   Copyright (c) 2006-2007 Frank Blumenberg
//   Copyright (c) 2010-2016 Tao Yue
//
// Portions of this file are provided under the BSD 3-clause License:
//   Copyright (c) 2006, Jonas Beckeman
//
// See LICENSE.txt for complete licensing and attribution information.
//
/////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PhotoshopFile
{
  /// <summary>
  /// Contains settings and callbacks that affect the loading of a PSD file.
  /// </summary>
  public class LoadContext
  {
    public Encoding Encoding { get; set; }

    /// <summary>
    /// If true the image data of the layers is loaded, else it's skipped (default): the channels of the layers then have neither
    /// <see cref="Channel.ImageDataRaw"/> nor <see cref="Channel.ImageData"/>, <see cref="PsdFile.HasLayerImageData"/> is false and the file can't be saved.
    /// The composite image (<see cref="PsdFile.BaseLayer"/>) and the layer records (names, rects, additional info such as text) are always loaded.
    /// </summary>
    public bool LoadLayerImageData { get; set; }

    /// <summary>
    /// If true the (not ZIP compressed) composite image data (<see cref="PsdFile.BaseLayer"/>) is read into one buffer rented from
    /// <see cref="System.Buffers.ArrayPool{T}.Shared"/>, dispose the <see cref="PsdFile"/> to return it.
    /// The channels expose it with <see cref="Channel.ImageDataRawMemory"/>, reading <see cref="Channel.ImageDataRaw"/> copies it to an array.
    /// Default is false (one array per channel).
    /// </summary>
    public bool PoolCompositeImageData { get; set; }

    public LoadContext()
    {
      Encoding = Encoding.Default;
    }

    public virtual void OnLoadLayersHeader(PsdFile psdFile)
    {
    }

    public virtual void OnLoadLayerHeader(Layer layer)
    {
    }
  }
}
