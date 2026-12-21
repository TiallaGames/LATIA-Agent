import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import sharp from 'sharp';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'../..');
const source=path.join(root,'assets/latia/app-icon-original-crop.png');
const crop=JSON.parse(await fs.readFile(path.join(root,'assets/latia/app-icon-crop.json'),'utf8'));
await sharp(path.join(root,crop.source)).extract(crop.crop).png().toFile(source);
const output=path.join(root,'assets/app-icons');
await fs.mkdir(output,{recursive:true});
const background='#faf5fc';
const padding=16;
const master=await sharp(source).resize(1024-padding*2,1024-padding*2,{fit:'contain',background:'#00000000'}).extend({top:padding,bottom:padding,left:padding,right:padding,background:'#00000000'}).png().toBuffer();
const opaque=await sharp(master).flatten({background}).removeAlpha().png().toBuffer();
await fs.writeFile(path.join(output,'app-icon-1024.png'),master);
await fs.writeFile(path.join(output,'app-icon-1024-opaque.png'),opaque);
const sizes=[16,24,32,48,64,128,256];
const pngs=await Promise.all(sizes.map(size=>sharp(master).resize(size,size).png().toBuffer()));
const header=Buffer.alloc(6+16*sizes.length);header.writeUInt16LE(1,2);header.writeUInt16LE(sizes.length,4);
let offset=header.length;
for(let i=0;i<sizes.length;i++){const at=6+i*16;header[at]=header[at+1]=sizes[i]===256?0:sizes[i];header.writeUInt16LE(1,at+4);header.writeUInt16LE(32,at+6);header.writeUInt32LE(pngs[i].length,at+8);header.writeUInt32LE(offset,at+12);offset+=pngs[i].length;}
const ico=Buffer.concat([header,...pngs]);
await fs.writeFile(path.join(root,'assets/llatia.ico'),ico);
await fs.writeFile(path.join(root,'assets/tray-icon.ico'),ico);
const chunks=[];
for(const [type,size] of [['icp4',16],['icp5',32],['icp6',64],['ic07',128],['ic08',256],['ic09',512],['ic10',1024]]){
  const image=await sharp(master).resize(size,size).png().toBuffer();const chunk=Buffer.alloc(8);chunk.write(type);chunk.writeUInt32BE(image.length+8,4);chunks.push(chunk,image);
}
const icnsHeader=Buffer.alloc(8);icnsHeader.write('icns');icnsHeader.writeUInt32BE(8+chunks.reduce((n,b)=>n+b.length,0),4);
await fs.writeFile(path.join(root,'assets/llatia.icns'),Buffer.concat([icnsHeader,...chunks]));

const android=path.join(output,'android/res');
for(const [density,size] of [['mdpi',48],['hdpi',72],['xhdpi',96],['xxhdpi',144],['xxxhdpi',192]]){
  const directory=path.join(android,'mipmap-'+density);await fs.mkdir(directory,{recursive:true});
  const image=await sharp(opaque).resize(size,size).png().toBuffer();await fs.writeFile(path.join(directory,'ic_launcher.png'),image);
  const mask=Buffer.from(`<svg width="${size}" height="${size}"><circle cx="${size/2}" cy="${size/2}" r="${size/2}" fill="white"/></svg>`);
  await sharp(image).ensureAlpha().composite([{input:mask,blend:'dest-in'}]).png().toFile(path.join(directory,'ic_launcher_round.png'));
}
await fs.mkdir(path.join(android,'drawable-nodpi'),{recursive:true});
await sharp(master).resize(340,340).extend({top:46,bottom:46,left:46,right:46,background:'#00000000'}).png().toFile(path.join(android,'drawable-nodpi/app_icon_foreground.png'));
await fs.mkdir(path.join(android,'mipmap-anydpi-v26'),{recursive:true});
await fs.mkdir(path.join(android,'values'),{recursive:true});
await fs.writeFile(path.join(android,'values/app_icon_colors.xml'),`<resources><color name="latia_app_icon_background">${background}</color></resources>\n`);
for(const name of ['ic_launcher','ic_launcher_round'])await fs.writeFile(path.join(android,'mipmap-anydpi-v26',name+'.xml'),'<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android"><background android:drawable="@color/latia_app_icon_background"/><foreground android:drawable="@drawable/app_icon_foreground"/></adaptive-icon>\n');
const ios=path.join(output,'ios/AppIcon.appiconset');await fs.mkdir(ios,{recursive:true});
const slots=[['iphone',20,2],['iphone',20,3],['iphone',29,2],['iphone',29,3],['iphone',40,2],['iphone',40,3],['iphone',60,2],['iphone',60,3],['ipad',20,1],['ipad',20,2],['ipad',29,1],['ipad',29,2],['ipad',40,1],['ipad',40,2],['ipad',76,1],['ipad',76,2],['ipad',83.5,2],['ios-marketing',1024,1]];
const images=[];
for(const [idiom,size,scale] of slots){const pixels=size*scale,filename='icon-'+pixels+'.png';await sharp(opaque).resize(pixels,pixels).removeAlpha().png().toFile(path.join(ios,filename));images.push({idiom,size:`${size}x${size}`,scale:scale+'x',filename});}
await fs.writeFile(path.join(ios,'Contents.json'),JSON.stringify({images,info:{version:1,author:'TIALLA'}},null,2)+'\n');
await fs.writeFile(path.join(output,'manifest.json'),JSON.stringify({identity:'LATIA',source:'assets/latia/app-icon-original-crop.png',reference:'assets/latia/app-icon-reference.png',method:'original-pixel crop and resize',padding,desktop:'transparent',mobileBackground:background,windowsSizes:sizes,iosSlots:images.length,androidAdaptiveForeground:432},null,2)+'\n');
if(header.readUInt16LE(4)!==7)throw Error('ICO frame count mismatch');
for(const item of images){const m=await sharp(path.join(ios,item.filename)).metadata();const pixels=Number(item.size.split('x')[0])*parseInt(item.scale);if(m.width!==pixels||m.height!==pixels||m.hasAlpha)throw Error('Invalid iOS icon: '+item.filename);}
console.log(JSON.stringify({windows:'assets/llatia.ico',macOS:'assets/llatia.icns',android:'assets/app-icons/android/res',iOS:'assets/app-icons/ios/AppIcon.appiconset',verified:true}));
