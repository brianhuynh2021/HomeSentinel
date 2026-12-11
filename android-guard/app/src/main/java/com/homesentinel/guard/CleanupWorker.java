package com.homesentinel.guard;

import android.content.Context;
import androidx.annotation.NonNull;
import androidx.work.ExistingPeriodicWorkPolicy;
import androidx.work.PeriodicWorkRequest;
import androidx.work.WorkManager;
import androidx.work.Worker;
import androidx.work.WorkerParameters;
import java.util.concurrent.TimeUnit;

/** Cleanup only: this worker never opens the camera or starts monitoring in the background. */
public final class CleanupWorker extends Worker {
    public CleanupWorker(@NonNull Context context,@NonNull WorkerParameters params){super(context,params);}
    @NonNull @Override public Result doWork(){
        try(PhotoQueue queue=new PhotoQueue(getApplicationContext())){queue.expire(System.currentTimeMillis());return Result.success();}
        catch(Exception e){return Result.retry();}
    }
    static void schedule(Context context){
        WorkManager.getInstance(context).enqueueUniquePeriodicWork("guard-photo-cleanup",ExistingPeriodicWorkPolicy.KEEP,
                new PeriodicWorkRequest.Builder(CleanupWorker.class,15,TimeUnit.MINUTES).build());
    }
}
