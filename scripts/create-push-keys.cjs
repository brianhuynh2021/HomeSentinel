// Run once per deployment. Never overwrite keys or print the private key.
const {generateKeyPairSync}=require('node:crypto');
const {writeFileSync}=require('node:fs');
const contact=process.argv[2];
if(!/^mailto:[a-zA-Z0-9_.+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$/.test(contact||''))
  throw new Error('Pass the operator contact as mailto:address@example.org');
const {privateKey}=generateKeyPairSync('ec',{namedCurve:'prime256v1'});
const {x,y,d}=privateKey.export({format:'jwk'});
const pub=Buffer.concat([Buffer.from([4]),Buffer.from(x,'base64url'),Buffer.from(y,'base64url')]);
writeFileSync('.env.webpush',[
  'PUSH_SUBJECT='+contact,'PUSH_PUBLIC_KEY='+pub.toString('base64url'),'PUSH_PRIVATE_KEY='+d,''
].join('\n'),{flag:'wx',mode:0o600});
