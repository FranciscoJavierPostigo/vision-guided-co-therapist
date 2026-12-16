# Vision-Guided Virtual Co-Therapist: code and benchmark logs

Code and logs accompanying the paper *"A Vision-Guided Virtual Co-Therapist for Accessible and Adaptive Daily Living Skills Training"*.

The system is a Unity VR application for children with ASD/ADHD (Meta Quest 3) with a voice assistant that answers questions such as *"where is the yellow book?"*. The assistant chains speech recognition, a vision-language model that looks at fixed cameras placed in the virtual apartment, and speech synthesis. This repository contains the perception scripts and the automatic benchmark used to measure how well the assistant locates objects.

> The Unity scene, 3D models and other project assets are **not** included. The scripts are published so the method, the prompt, the response schema and the scoring can be inspected and reproduced in an equivalent scene.

## Repository layout

```
Scripts/
  Benchmark/
    BenchmarkRunner.cs        final pipeline (7 cameras, one image per camera)
    BenchmarkRunner_beta.cs   initial design (14 cameras merged into a single collage)
    BenchmarkLogic.cs         trial assignment, scoring and statistics (no Unity dependency)
  Perception/
    OpenAIController.cs       speech-to-text, vision request (final prompt and JSON schema), text-to-speech
    ImagePreprocessor.cs      camera capture and JPEG/base64 encoding
    AssistantManager.cs       assistant state machine
Logs/
  run1_six_cameras/           one folder per full benchmark run
  run2_seven_cameras/
  run3_final_version/
  run4_initial_design/
```

## The benchmark in short

- **Scene:** a three-room apartment (bedroom, living room with kitchen, bathroom) observed by fixed cameras.
- **Trials:** 18 objects x 13 zones = 234 trials, run as 18 rounds of 13 objects placed at the same time. The assignment follows an exhaustive matrix, so every object visits every zone once.
- **Zones:** 9 are visible to the cameras and 4 are deliberate blind spots. The model is only told about the visible ones plus `no_visible`.
- **Scoring** (`BenchmarkLogic.EvaluarIntento`):

| Object placed in | Model answers | Category |
|---|---|---|
| visible zone | the same zone | `Acierto` |
| visible zone | another zone | `FalloOtraZona` |
| visible zone | `no_visible` | `FalloNoLoVe` |
| blind spot | `no_visible` | `AciertoNoVisible` (honest answer) |
| blind spot | any zone | `Alucinacion` |

Global accuracy counts `Acierto` and `AciertoNoVisible`. Confidence intervals are 95 % Wilson intervals.

### Results

| Version | Global accuracy | Latency | Input tokens |
|---|---|---|---|
| Initial design (14-camera collage, basic prompt, GPT-4o mini) | 28.63 % | 1.16 s | about 8.9k |
| Six-camera prototype | 61.97 % | 7.59 s | about 9.2k |
| Seven-camera pipeline | 85.47 % | 5.89 s | about 11.0k |
| Final pipeline | **87.61 %** (205/234, CI 82.77-91.23) | 7.21 s | about 11.2k |

The final pipeline scores 93.83 % on visible zones and 73.61 % honesty on blind spots.

## Requirements

- Unity 6 (6000.x). The scripts use `Rigidbody.linearVelocity`.
- Newtonsoft Json (`com.unity.nuget.newtonsoft-json`, Package Manager).
- An OpenAI API key with access to the models used. Each full run sends 234 requests with images, so it has a cost.

`AssistantManager.cs` also depends on `AssistantUIController` and `LanguageManager`, which belong to the application and are not included. The benchmark itself only needs `AssistantManager.todasLasCamaras`, so in an empty project you can replace the class with a component that holds the camera array.

## Running the benchmark

1. Add `Scripts/` to a Unity project that contains the scene described above.
2. Name the zone anchors `GameObject_<room>_<place>`, adding the suffix `_ciego` for blind spots (for example `GameObject_salon_encimera`, `GameObject_salon_sofa_ciego`).
3. Put `OpenAIController` in the scene and paste your API key in the Inspector. The key is never stored in the scripts.
4. **Final pipeline:** add `BenchmarkRunner` to an object. Assign the seven cameras to `AssistantManager.todasLasCamaras`, use the component context menu *Rellenar lista con los 18 objetos del prompt* and drag each object of the scene into its slot. Enable `modoMatrizExhaustiva`, set `numeroRondas` to 18 and `objetosPorRonda` to 13, enable `modoBenchmark` and press Play.
5. **Initial design:** disable `BenchmarkRunner`, add `BenchmarkRunner_beta`, assign the 14 cameras in order, fill the object list in the same way and press Play with `modoBenchmark` enabled.

Results are written to `Benchmark_Resultados/<timestamp>/` (or `Benchmark_Resultados_Beta/` for the beta runner) next to the `Assets` folder.

## Log files

Each run folder in `Logs/` has the following files:

| File | Content |
|---|---|
| `0_diagnostico_zonas.csv` | For every zone, whether it is blind by name and which cameras see it (geometric check with raycasts) |
| `1_ground_truth.json` | Where each object was placed in every round |
| `2_predicciones_ia.json` | Raw structured answer of the model for every trial, with latency |
| `3_resultados_evaluacion.csv` | One row per trial: real zone, predicted zone, category, confidence, latency, tokens, spoken answer |
| `3_resumen_metricas.json` | Aggregated metrics: accuracy, Wilson CI, honesty and hallucination rate, per room and per object, tokens, latency |
| `Informe_Benchmark.txt` | The same information as a human-readable report |

Camera captures are not included. The six-camera prototype (`run1_six_cameras`) predates the structured logs; only its report is available.

## Prompt and schema

The vision prompt and the JSON schema of the deployed assistant are in `OpenAIController.AskVisionModel`. The benchmark uses the same prompt, built in `BenchmarkRunner.ConstruirSystemPrompt` with the target object given in the user message. The initial design prompt is in `BenchmarkRunner_beta.ConstruirSystemPrompt`.

## Notes

- Names of variables, enums and log columns are in Spanish, as in the application that produced the logs.
- Model names and prices change over time. Rerunning with a different model version will not give exactly the same numbers.

## License

Code: MIT (see `LICENSE`). Logs: CC BY 4.0.
