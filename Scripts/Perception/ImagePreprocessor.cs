using UnityEngine;
using System.Collections.Generic;

public class ImagePreprocessor : MonoBehaviour
{
    public RenderTexture sharedRenderTexture;

    [Header("Calidad Visual para OpenAI Vision")]
    [Tooltip("Actívalo para capturar a 1366x768 (16:9) con 4x MSAA (+77% píxeles efectivos en OpenAI Vision sin recortar encuadre vertical).")]
    public bool forzarPanoramico16_9 = true;

    [Range(75, 100)]
    public int calidadJpeg = 95;

    public List<string> CaptureSeparateImages(Camera[] camarasHabitacion)
    {
        List<string> base64Images = new List<string>();
        if (camarasHabitacion == null || camarasHabitacion.Length == 0) return base64Images;

        int ancho = forzarPanoramico16_9 ? 1366 : sharedRenderTexture.width;
        int alto = forzarPanoramico16_9 ? 768 : sharedRenderTexture.height;

        RenderTexture rtDestino = forzarPanoramico16_9
            ? RenderTexture.GetTemporary(ancho, alto, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default, 4)
            : sharedRenderTexture;

        for (int i = 0; i < camarasHabitacion.Length; i++)
        {
            Camera cam = camarasHabitacion[i];
            Rect originalRect = cam.rect;

            cam.rect = new Rect(0, 0, 1, 1);
            cam.targetTexture = rtDestino;
            cam.Render();

            RenderTexture.active = rtDestino;
            Texture2D fotoFinal = new Texture2D(ancho, alto, TextureFormat.RGB24, false);
            fotoFinal.ReadPixels(new Rect(0, 0, ancho, alto), 0, 0);
            fotoFinal.Apply();
            RenderTexture.active = null;

            cam.targetTexture = null;
            cam.rect = originalRect;

            byte[] bytesImagen = fotoFinal.EncodeToJPG(calidadJpeg);
            Destroy(fotoFinal);

            base64Images.Add(System.Convert.ToBase64String(bytesImagen));
        }

        if (forzarPanoramico16_9 && rtDestino != null)
        {
            RenderTexture.ReleaseTemporary(rtDestino);
        }

        Debug.Log($"Capturadas {base64Images.Count} imágenes individuales ({ancho}x{alto}, JPEG {calidadJpeg}).");
        return base64Images;
    }
}