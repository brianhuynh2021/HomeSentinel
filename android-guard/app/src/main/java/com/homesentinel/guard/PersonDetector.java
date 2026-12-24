package com.homesentinel.guard;

import android.content.Context;
import android.graphics.Bitmap;
import org.tensorflow.lite.DataType;
import org.tensorflow.lite.Interpreter;
import java.io.FileInputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.channels.FileChannel;
import java.util.HashMap;
import java.util.Map;

final class PersonDetector implements AutoCloseable {
    private final Interpreter model;
    private final ByteBuffer input=ByteBuffer.allocateDirect(300*300*3).order(ByteOrder.nativeOrder());
    PersonDetector(Context context) throws Exception {
        try(var fd=context.getAssets().openFd("person.tflite");var stream=new FileInputStream(fd.getFileDescriptor())){
            ByteBuffer bytes=stream.getChannel().map(FileChannel.MapMode.READ_ONLY,fd.getStartOffset(),fd.getDeclaredLength());
            model=new Interpreter(bytes,new Interpreter.Options().setNumThreads(2));
        }
        if(model.getInputTensor(0).dataType()!=DataType.UINT8 || model.getInputTensor(0).shape()[1]!=300)throw new IllegalStateException("Model không đúng định dạng.");
    }
    java.util.List<VehicleWatch.Box> detect(Bitmap source) {
        Bitmap scaled=Bitmap.createScaledBitmap(source,300,300,true);int[] pixels=new int[300*300];scaled.getPixels(pixels,0,300,0,0,300,300);
        if(scaled!=source)scaled.recycle();input.rewind();
        for(int pixel:pixels){input.put((byte)(pixel>>16));input.put((byte)(pixel>>8));input.put((byte)pixel);}input.rewind();
        float[][][] boxes=new float[1][10][4];float[][] classes=new float[1][10],scores=new float[1][10];float[] count=new float[1];
        Map<Integer,Object> outputs=new HashMap<>();outputs.put(0,boxes);outputs.put(1,classes);outputs.put(2,scores);outputs.put(3,count);
        model.runForMultipleInputsOutputs(new Object[]{input},outputs);
        // Bundled COCO labelmap starts at class 0: person. No network or cloud inference.
        var result=new java.util.ArrayList<VehicleWatch.Box>();
        for(int i=0;i<Math.min(10,(int)count[0]);i++){
            int kind=(int)classes[0][i];
            float[] b=boxes[0][i];
            if(VehicleWatch.label(kind)!=null && scores[0][i]>=.55f && b[2]>b[0] && b[3]>b[1])
                result.add(new VehicleWatch.Box(kind,scores[0][i],b[1],b[0],b[3],b[2]));
        }
        return result;
    }
    @Override public void close(){model.close();}
}
