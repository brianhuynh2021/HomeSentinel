# Bundled components

- `app/src/main/assets/person.tflite`: TensorFlow SSD MobileNet v1 quantized COCO detector, metadata revision 2. Source: https://storage.googleapis.com/download.tensorflow.org/models/tflite/task_library/object_detection/android/lite-model_ssd_mobilenet_v1_1_metadata_2.tflite . SHA-256: `cbdecd08b44c5dea3821f77c5468e2936ecfbf43cde0795a2729fdb43401e58b`. Apache 2.0 terms are in `MODEL-LICENSE.txt`. The embedded `labelmap.txt` begins with `person` at index 0. The app filters this class and does not identify people. Gradle verifies the asset checksum before builds.
- AndroidX CameraX, Activity, Lifecycle and WorkManager: Apache 2.0, fetched through Gradle from Google's Maven repository.
- Google LiteRT 1.4.2 standalone interpreter/API: Apache 2.0, bundled through Gradle; no Play services runtime or model download is required.
- ZXing Android Embedded 4.3.0 / ZXing: Apache 2.0, fetched through Gradle, used only for the pairing QR scanner.
- Gradle wrapper/distribution: Apache 2.0. The wrapper pins Gradle 8.11.1 and its distribution SHA-256.

The portal separately bundles qrcode-generator 1.4.4 under MIT; see `../wwwroot/vendor/LICENSE-qrcode.txt`.

Android Guard 0.5 uses io.github.webrtc-sdk:android:125.6422.07 for video-only WebRTC. See https://github.com/webrtc-sdk/android for licensing.
