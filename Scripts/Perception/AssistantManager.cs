using UnityEngine;
using System.Collections;
using System.Collections.Generic;

public class AssistantManager : MonoBehaviour
{
    public enum EstadoIA { Reposo, Escuchando, Pensando, Respondiendo }
    public EstadoIA estadoActual = EstadoIA.Reposo;

    [Header("Referencias a otros componentes")]
    public AssistantUIController uiController;
    public ImagePreprocessor imagePreprocessor;
    public OpenAIController openAIController;

    public AudioSource altavozIA;

    [Header("Visión Global y Contexto")]
    public Camera[] todasLasCamaras;

    [HideInInspector]
    public string ubicacionActual = "Desconocida";

    private AudioClip recordedAudio;
    private string microphoneName = null;

    void Start()
    {
        if (Microphone.devices.Length > 0)
            microphoneName = Microphone.devices[0];
        else
            Debug.LogWarning("No se detectó ningún micrófono en el dispositivo.");

        LanguageManager.alCambiarIdioma += RefrescarIdiomaUI;
    }

    void OnEnable()
    {
        if (LanguageManager.instancia != null) ResetearEstado();
    }

    void OnDestroy()
    {
        LanguageManager.alCambiarIdioma -= RefrescarIdiomaUI;
    }

    public void ResetearEstado()
    {
        estadoActual = EstadoIA.Reposo;
        RefrescarIdiomaUI();
    }

    private void RefrescarIdiomaUI()
    {
        if (estadoActual == EstadoIA.Reposo)
        {
            uiController.SetEstadoReposo(!LanguageManager.instancia.esIngles);
        }
    }

    public void OnMicrophoneButtonClicked()
    {
        if (estadoActual == EstadoIA.Pensando || estadoActual == EstadoIA.Respondiendo) return;

        if (estadoActual == EstadoIA.Reposo) StartRecording();
        else if (estadoActual == EstadoIA.Escuchando) StopRecordingAndProcess();
    }

    private void StartRecording()
    {
        if (microphoneName == null) return;

        estadoActual = EstadoIA.Escuchando;
        uiController.SetEstadoEscuchando(!LanguageManager.instancia.esIngles);
        recordedAudio = Microphone.Start(microphoneName, false, 10, 44100);
    }

    private void StopRecordingAndProcess()
    {
        estadoActual = EstadoIA.Pensando;
        Microphone.End(microphoneName);

        bool esEspanol = !LanguageManager.instancia.esIngles;
        string textoTransicion = esEspanol ? "Déjame mirar por la habitación por ti..." : "Let me look around the room for you...";
        uiController.SetEstadoPensando(esEspanol);
        uiController.textoAyuda.text = textoTransicion;

        StartCoroutine(openAIController.TranscribeAudio(recordedAudio, AlTerminarDeEscuchar));
    }

    private void AlTerminarDeEscuchar(string textoTranscrito)
    {
        Debug.Log("<color=cyan><b>WHISPER ESCUCHÓ:</b> " + textoTranscrito + "</color>");

        List<string> base64Images = imagePreprocessor.CaptureSeparateImages(todasLasCamaras);

        for (int i = 0; i < base64Images.Count; i++)
        {
            byte[] imageBytes = System.Convert.FromBase64String(base64Images[i]);
            System.IO.File.WriteAllBytes($"FOTO_IA_DEBUG_{i + 1}.jpg", imageBytes);
        }
        Debug.Log($"Guardadas {base64Images.Count} fotos individuales en la carpeta principal del proyecto.");

        StartCoroutine(openAIController.AskVisionModel(textoTranscrito, base64Images, ubicacionActual, AlRecibirRespuestaVisual));
    }

    private void AlRecibirRespuestaVisual(string respuestaIA)
    {
        Debug.Log("<color=green><b>GPT-6 RESPONDE:</b> " + respuestaIA + "</color>");

        StartCoroutine(openAIController.TextToSpeech(respuestaIA, (clipDeVoz) =>
        {
            estadoActual = EstadoIA.Respondiendo;
            uiController.SetEstadoRespondiendo(respuestaIA);

            if (clipDeVoz != null && altavozIA != null)
            {
                altavozIA.clip = clipDeVoz;
                altavozIA.Play();
            }
        }));
    }
}