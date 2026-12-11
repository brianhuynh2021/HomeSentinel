package com.homesentinel.guard;

import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;
import java.util.UUID;

/** App-private encrypted photos; no more than 20 photos, each <=350 KB, expiring after 24h. */
final class PhotoQueue extends SQLiteOpenHelper {
    static final int MAX_COUNT=20,MAX_BYTES=350_000;
    static final long MAX_AGE=24*60*60*1000L;
    static final class Item {
        final String id,reason;final byte[] jpeg;final int attempts;final long created;
        Item(String id,String reason,byte[] jpeg,int attempts,long created){this.id=id;this.reason=reason;this.jpeg=jpeg;this.attempts=attempts;this.created=created;}
    }
    PhotoQueue(Context c){super(c,"guard-photos.db",null,1);}
    @Override public void onCreate(SQLiteDatabase db){db.execSQL("CREATE TABLE photos(id TEXT PRIMARY KEY,reason TEXT NOT NULL,photo BLOB NOT NULL,created INTEGER NOT NULL,attempts INTEGER NOT NULL DEFAULT 0,due INTEGER NOT NULL)");}
    @Override public void onUpgrade(SQLiteDatabase db,int oldVersion,int newVersion){throw new IllegalStateException("Unsupported queue schema");}
    synchronized int add(String reason,byte[] jpeg,long now) throws Exception {
        if(jpeg.length>MAX_BYTES)throw new IllegalArgumentException("Ảnh vượt 350 KB.");
        byte[] encrypted=Secrets.encrypt(jpeg);SQLiteDatabase db=getWritableDatabase();db.beginTransaction();int dropped;
        try {
            dropped=db.delete("photos","created<?",new String[]{Long.toString(now-MAX_AGE)});
            while(count(db)>=MAX_COUNT){db.execSQL("DELETE FROM photos WHERE id IN (SELECT id FROM photos ORDER BY created,id LIMIT 1)");dropped++;}
            ContentValues row=new ContentValues();row.put("id",UUID.randomUUID().toString());row.put("reason",reason);row.put("photo",encrypted);row.put("created",now);row.put("due",now);
            db.insertOrThrow("photos",null,row);db.setTransactionSuccessful();return dropped;
        } finally {db.endTransaction();}
    }
    synchronized int expire(long now){return getWritableDatabase().delete("photos","created<? OR attempts>=8",new String[]{Long.toString(now-MAX_AGE)});}
    synchronized Item next(long now) throws Exception {
        try(Cursor c=getReadableDatabase().rawQuery("SELECT id,reason,photo,attempts,created FROM photos WHERE due<=? AND created>=? AND attempts<8 ORDER BY created,id LIMIT 1",new String[]{Long.toString(now),Long.toString(now-MAX_AGE)})){
            return c.moveToFirst()?new Item(c.getString(0),c.getString(1),Secrets.decrypt(c.getBlob(2)),c.getInt(3),c.getLong(4)):null;
        }
    }
    synchronized int count(){return count(getReadableDatabase());}
    private int count(SQLiteDatabase db){try(Cursor c=db.rawQuery("SELECT count(*) FROM photos",null)){c.moveToFirst();return c.getInt(0);}}
    synchronized void remove(String id){getWritableDatabase().delete("photos","id=?",new String[]{id});}
    synchronized void retry(Item item,long now){ContentValues row=new ContentValues();row.put("attempts",item.attempts+1);row.put("due",now+GuardPolicy.retryDelay(item.attempts+1));getWritableDatabase().update("photos",row,"id=?",new String[]{item.id});}
    synchronized void clear(){getWritableDatabase().delete("photos",null,null);}
}
