let loadingDetector = null;
function loadDetectorScript(src) {
  return new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = src;
    script.onload = resolve;
    script.onerror = () => {
      script.remove();
      reject(new Error('Không tải được bộ nhận diện người. Kiểm tra kết nối rồi thử lại.'));
    };
    document.head.append(script);
  });
}
function getPersonDetector() {
  if (!loadingDetector)
    loadingDetector = (async () => {
      if (!window.cocoSsd) {
        if (!window.tf) await loadDetectorScript('/vendor/person/tf.min.js');
        await loadDetectorScript('/vendor/person/coco-ssd.min.js');
      }
      if (!window.cocoSsd) throw new Error('Không tải được bộ nhận diện người.');
      return window.cocoSsd.load({ base: 'lite_mobilenet_v2', modelUrl: '/vendor/person/model.json' });
    })().catch((error) => {
      loadingDetector = null;
      throw error;
    });
  return loadingDetector;
}
async function detectPeople(model, frame) {
  const predictions = await model.detect(frame, 20, 0.4);
  return predictions.filter((item) => item.class === 'person' && item.score >= 0.4 && Array.isArray(item.bbox));
}
