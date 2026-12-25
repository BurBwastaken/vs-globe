import zipfile,os,sys
# pack.py <out.zip>: run in the mod's folder
z=zipfile.ZipFile(sys.argv[1],'w',zipfile.ZIP_DEFLATED); z.write('bin/vsglobe.dll','vsglobe.dll'); z.write('modinfo.json','modinfo.json'); z.write('THIRD-PARTY.md','THIRD-PARTY.md'); z.write('LICENSE','LICENSE'); z.write('NOTICE','NOTICE'); z.write('modicon.png','modicon.png')
for d,_,fs in os.walk('assets'):
    for f in sorted(fs): z.write(os.path.join(d,f),os.path.join(d,f))
z.close()
